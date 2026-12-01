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
    // ---- pinned ghosts ------------------------------------------------------

    /// <summary>Whether the playhead's frame is pinned as a ghost.</summary>
    public bool CurrentFrameIsGhost =>
        Scene.GhostFrames?.Contains(CurrentFrameIndex) == true;

    public string GhostPinLabel => CurrentFrameIsGhost ? "Unpin ghost" : "Pin as ghost";

    /// <summary>
    /// Pin or unpin the playhead's frame, so it stays ghosted wherever the
    /// playhead goes — the two sheets you leave on the pegs while drawing the
    /// breakdown between them.
    /// </summary>
    [RelayCommand]
    public void ToggleGhostFrame()
    {
        var index = CurrentFrameIndex;
        var scene = Scene;
        var pinned = scene.GhostFrames ?? [];
        if (!pinned.Remove(index)) pinned.Add(index);
        // Absent unless used, so a document that never pins writes no key.
        scene.GhostFrames = pinned.Count > 0 ? pinned : null;
        NotifyGhostPins();
    }

    [RelayCommand]
    public void ClearGhostFrames()
    {
        if (Scene.GhostFrames is null) return;
        Scene.GhostFrames = null;
        NotifyGhostPins();
    }

    private void NotifyGhostPins()
    {
        OnPropertyChanged(nameof(CurrentFrameIsGhost));
        OnPropertyChanged(nameof(GhostPinLabel));
        OnPropertyChanged(nameof(HasGhostFrames));
        MarkDocumentEdited();
        _publish.InvalidateWholeCanvas();
        PublishSnapshot();
    }

    public bool HasGhostFrames => Scene.HasGhostFrames;

    // ---- stroke stabilizer (input smoothing) -----------------------------------



    public IReadOnlyList<SmoothingMode> SmoothingChoices { get; } = Enum.GetValues<SmoothingMode>();

    /// <summary>
    /// Steadies the hand along the stroke in flight. Reset by <c>Begin</c> at every
    /// pen-down, so nothing carries between strokes.
    /// </summary>
    private readonly StrokeStabilizer _stabilizer = new();

    /// <summary>
    /// The settings the stabilizer should run with for the brush in hand.
    /// </summary>
    private BrushStabilisation EffectiveStabilisation =>
        CurrentToolSettings.Stabilisation ?? _appStabilisation;

    /// <summary>
    /// Does this brush steady the hand its own way, or follow the application?
    /// </summary>
    /// <remarks>
    /// Turning it on copies whatever is currently in effect, so ticking the box
    /// never changes how the brush draws — it only changes what the sliders are
    /// now editing. Turning it off drops the brush's copy and hands the sliders
    /// back to the application's, which is the way back to absent.
    /// </remarks>
    public bool BrushHasOwnStabilisation
    {
        get => CurrentToolSettings.Stabilisation is not null;
        set
        {
            if (value == BrushHasOwnStabilisation) return;
            CurrentToolSettings.Stabilisation = value ? EffectiveStabilisation.Clone() : null;
            OnPropertyChanged();
            NotifySmoothingProperties();
            NotifyPresetProperties();
            PersistBrushState();
        }
    }

    private void NotifySmoothingProperties()
    {
        OnPropertyChanged(nameof(SmoothingMode));
        OnPropertyChanged(nameof(SmoothingWindow));
        OnPropertyChanged(nameof(SmoothingStrength));
        OnPropertyChanged(nameof(LazyRadius));
        OnPropertyChanged(nameof(LazyRadiusForCursor));
        OnPropertyChanged(nameof(BrushHasOwnStabilisation));
    }

    // Each of these edits whichever settings are in effect — the brush's own
    // when it has them, the application's otherwise. One set of controls, and
    // the checkbox beside them says which they are pointed at.

    public SmoothingMode SmoothingMode
    {
        get => EffectiveStabilisation.Mode;
        set
        {
            if (EffectiveStabilisation.Mode == value) return;
            EffectiveStabilisation.Mode = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SmoothStrokes));
            OnPropertyChanged(nameof(IsWindowSmoothing));
            OnPropertyChanged(nameof(IsEmaSmoothing));
            OnPropertyChanged(nameof(IsPulledStringSmoothing));
            OnPropertyChanged(nameof(LazyRadiusForCursor));
            PersistBrushState();
        }
    }

    /// <summary>Compat view (old XAML/tests): on = the classic light smoothing.</summary>
    public bool SmoothStrokes
    {
        get => SmoothingMode != SmoothingMode.Off;
        set => SmoothingMode = value ? SmoothingMode.Laplacian : SmoothingMode.Off;
    }

    public bool IsWindowSmoothing =>
        SmoothingMode is SmoothingMode.MovingAverage or SmoothingMode.SavitzkyGolay;

    public bool IsEmaSmoothing => SmoothingMode == SmoothingMode.Ema;

    public bool IsPulledStringSmoothing => SmoothingMode == SmoothingMode.PulledString;

    public double SmoothingWindow
    {
        get => EffectiveStabilisation.Window;
        set
        {
            var window = Math.Clamp((int)Math.Round(value) | 1, 3, 25);
            if (EffectiveStabilisation.Window == window) return;
            EffectiveStabilisation.Window = window;
            OnPropertyChanged();
            PersistBrushState();
        }
    }

    public double SmoothingStrength
    {
        get => EffectiveStabilisation.Strength;
        set
        {
            var strength = Math.Clamp(value, 0, 0.95);
            if (Math.Abs(EffectiveStabilisation.Strength - strength) < 0.001) return;
            EffectiveStabilisation.Strength = strength;
            OnPropertyChanged();
            PersistBrushState();
        }
    }

    public double LazyRadius
    {
        get => EffectiveStabilisation.LazyRadius;
        set
        {
            var radius = Math.Clamp(value, 4, 200);
            if (Math.Abs(EffectiveStabilisation.LazyRadius - radius) < 0.5) return;
            EffectiveStabilisation.LazyRadius = radius;
            OnPropertyChanged();
            OnPropertyChanged(nameof(LazyRadiusForCursor));
            PersistBrushState();
        }
    }

    /// <summary>Pulled-string dead-zone radius for the canvas gizmo (0 = hidden).</summary>
    public double LazyRadiusForCursor =>
        SmoothingMode == SmoothingMode.PulledString && IsPaintTool ? LazyRadius : 0;

    /// <summary>Raised while painting with a live smoothing mode: the smoothed brush anchor moved.</summary>
    public event Action<double, double>? LazyBrushMoved;

    /// <summary>Raised when the stroke ends and the gizmo anchor should clear.</summary>
    public event Action? LazyBrushCleared;

    [ObservableProperty]
    private bool _isPlaying;

    /// <summary>
    /// The playhead is being dragged along the ruler.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Separate from <see cref="IsPlaying"/> rather than folded into it,
    /// because only one thing is shared.</b> Both mean "the sequence is moving",
    /// which is all the tile gate asks (<c>ScenePassBuilder</c>). Everything else
    /// differs: a scrub draws onion ghosts and folds the layer stack, playback
    /// does neither, and the transport, the audio tick and the profiling all
    /// belong to playback alone. A single flag would have made every one of those
    /// a scrub too.
    /// </para>
    /// <para>
    /// <b>Set by the ruler's drag, and it must fall back to false.</b> The ruler
    /// clears it on release <em>and</em> on capture-lost — a drag that ends
    /// because the window lost the pointer is the case that would otherwise leave
    /// the canvas composing through tiles indefinitely.
    /// </para>
    /// </remarks>
    [ObservableProperty]
    private bool _isScrubbing;

    /// <summary>
    /// Compose the still picture through the bounded route the moment the drag
    /// ends.
    /// </summary>
    /// <remarks>
    /// <b>This is what keeps the tile route's own justification true.</b> Tiles
    /// are licensed while the sequence is moving because the pyramid's resample
    /// difference below 100% zoom only exists for as long as the motion does. The
    /// last publish of a drag is a tiled one, and nothing else republishes when
    /// the pointer is released — the playhead has not moved, so no frame change
    /// fires. Without this the artist is left looking at a pyramid-resampled
    /// still, which is precisely the thing the gate promises never to leave on
    /// screen.
    /// </remarks>
    partial void OnIsScrubbingChanged(bool value)
    {
        if (!value) PublishSnapshot();
    }

    /// <summary>
    /// Playback walks the sheet in order, which is the one access pattern an
    /// LRU is worst at — it evicts the frames at the start to make room for
    /// the ones at the end, so coming round the loop finds everything it is
    /// about to need has just been thrown away (B28). Evicting the most recent
    /// instead keeps the head of the sheet resident and turns a zero hit rate
    /// into about half.
    /// </summary>
    /// <remarks>
    /// Only for the duration of the scan. While drawing, the frames an artist
    /// returns to are the ones they touched last, which is the opposite
    /// prediction and the reason LRU is the default.
    /// </remarks>
    /// <summary>What the frame cache is currently evicting by. Test seam.</summary>
    internal FrameBitmapCache.EvictionOrder FrameCacheEviction => _cache.Eviction;

    partial void OnIsPlayingChanged(bool value)
    {
        // The rig goes away when playback starts and comes back when it stops
        // (unless it was asked to animate, in which case both are no-ops for
        // it). Without this the overlay would keep whatever it had when the
        // clock started — which is the frozen skeleton this gating exists to
        // remove.
        if (ArmatureEditMode) OnPropertyChanged(nameof(BoneChromes));

        // The playback quality takes effect on this flag, so when one is set
        // the flip is the same event as a zoom step: every cached frame is at
        // the other resolution, and the timings were measured there too. Both
        // transitions publish right after this handler — StartPlayback and
        // Pause each end in PublishSnapshot — so invalidating is enough.
        if (PlaybackQuality is { } playback && playback != CanvasQuality)
        {
            _publish.InvalidateWholeCanvas();
            _composeRing.InvalidateAll();
            Performance.Reset();
        }

        // Both caches: playback publishes through the tile store since Q62,
        // so the scan protection has to follow the frames wherever they live
        // (B182 — the tile half went unflipped for a while, and thrashed).
        // Stopping holds the playback tiles until the stills are ready (phase 3).
        _holdTilesAfterStop = !value && CanHoldTilesOnStop();

        var order = value
            ? FrameBitmapCache.EvictionOrder.MostRecent
            : FrameBitmapCache.EvictionOrder.LeastRecent;
        _cache.Eviction = order;
        _tileFrames.Eviction = order;

        // Cleared at the START of a run rather than the end, so a report always
        // describes the last thing the artist actually watched. Accumulating
        // across runs would average a cold first pass with warm later ones,
        // which is exactly the distinction B148 exists to make.
        if (value)
        {
            _tickProfile.Reset();
            _cache.ResetCounters();
        }

        // B152: the layer thumbnails were skipped for the whole run, so they are
        // showing whatever frame playback started on. Catching up once on the
        // stop costs one sweep; catching up per tick cost the frame rate.
        if (!value) RefreshLayerThumbs();

        // The trail gets the ghosts' playback rule and B152's treatment at
        // once: playing clears it (the one thing playback has to show is the
        // animation), stopping recomputes it once — never per tick, where its
        // bounds walk would be the thumbnail mistake again.
        RefreshMotionTrail();

        // The armature chrome and heat read the playhead's pose, skipped per
        // tick for B152's reason; the stop leaves the playhead wherever the
        // run ended, so they catch up here the way the thumbnails do.
        if (!value && ArmatureEditMode) RefreshArmatureAtPlayhead();
    }


    [ObservableProperty]
    private bool _sidebarVisible = true;

    // Which panels are open is the workspace's business now, not a set of
    // loose booleans. These stay because the View menu and a good deal of the
    // test suite already speak them, and forwarding is cheaper than renaming
    // both — but the layout is the single source of truth underneath.

    public bool ColorDockerVisible
    {
        get => Workspace.ColorDockerVisible;
        set => Workspace.ColorDockerVisible = value;
    }

    public bool SheetsDockerVisible
    {
        get => Workspace.SheetsDockerVisible;
        set => Workspace.SheetsDockerVisible = value;
    }

    public bool PaletteDockerVisible
    {
        get => Workspace.PaletteDockerVisible;
        set => Workspace.PaletteDockerVisible = value;
    }

    public bool GradientDockerVisible
    {
        get => Workspace.GradientDockerVisible;
        set => Workspace.GradientDockerVisible = value;
    }

    public bool ReferenceDockerVisible
    {
        get => Workspace.ReferenceDockerVisible;
        set => Workspace.ReferenceDockerVisible = value;
    }

    [RelayCommand]
    private void ToggleReferenceDocker() => ReferenceDockerVisible = !ReferenceDockerVisible;

    [RelayCommand]
    private void TogglePaletteDocker() => PaletteDockerVisible = !PaletteDockerVisible;

    [RelayCommand]
    private void ToggleGradientDocker() => GradientDockerVisible = !GradientDockerVisible;

    [RelayCommand]
    private void ToggleColorDocker() => ColorDockerVisible = !ColorDockerVisible;

    [RelayCommand]
    private void ToggleChannelsDocker() =>
        Workspace.ChannelsDockerVisible = !Workspace.ChannelsDockerVisible;

    [RelayCommand]
    private void ToggleSheetsDocker() => SheetsDockerVisible = !SheetsDockerVisible;

    [RelayCommand]
    private void ToggleProjectPanel() =>
        Workspace.SetVisible(Docking.DockPanelId.Project, !Workspace.ProjectPanelVisible);

    [RelayCommand]
    private void ToggleSymbolsPanel() =>
        Workspace.SetVisible(Docking.DockPanelId.Symbols, !Workspace.SymbolsPanelVisible);

    /// <remarks>
    /// The navigator's picture is only composited while the panel is open
    /// (Q110), so closing it has to refresh once — otherwise the last picture
    /// is held for as long as the session lasts.
    /// </remarks>
    [RelayCommand]
    private void ToggleNavigator()
    {
        Workspace.NavigatorVisible = !Workspace.NavigatorVisible;
        RefreshNavigatorThumb();
    }

    [RelayCommand]
    private void ToggleHistoryPanel() =>
        Workspace.SetVisible(Docking.DockPanelId.History, !Workspace.HistoryPanelVisible);

    [RelayCommand]
    private void ToggleLayersPanel() =>
        Workspace.SetVisible(Docking.DockPanelId.Layers, !Workspace.LayersPanelVisible);

    /// <summary>The toolbar's gear: always OPENS — a gear that closed the
    /// panel you were looking at would read as a broken button.</summary>
    /// <remarks>
    /// <b>Showing is not enough now that the panel ships docked</b> (Q109). It
    /// arrives tabbed behind the project tree, so a panel that is already
    /// <em>visible</em> but is the tab at the back needs bringing forward —
    /// without the activate, the gear did nothing at all for anybody whose
    /// workspace had it grouped, which is now everybody's.
    /// </remarks>
    [RelayCommand]
    private void OpenToolOptions()
    {
        Workspace.SetVisible(Docking.DockPanelId.ToolOptions, true);
        Workspace.Activate(Docking.DockPanelId.ToolOptions);
    }

    /// <remarks>
    /// The toggle's "open" half goes through <see cref="OpenToolOptions"/> so
    /// the two cannot disagree about what opening means — the bug above, one
    /// button along.
    /// </remarks>
    [RelayCommand]
    private void ToggleToolOptionsDocker()
    {
        if (Workspace.ToolOptionsDockerVisible
            && Workspace.IsActiveInItsSlot(Docking.DockPanelId.ToolOptions))
        {
            Workspace.SetVisible(Docking.DockPanelId.ToolOptions, false);
            return;
        }
        OpenToolOptions();
    }

    [RelayCommand]
    private void ToggleXsheetDocker() =>
        Workspace.SetVisible(Docking.DockPanelId.Xsheet, !Workspace.XsheetDockerVisible);

    [RelayCommand]
    private void ToggleGraphEditorDocker() =>
        Workspace.SetVisible(Docking.DockPanelId.GraphEditor, !Workspace.GraphEditorDockerVisible);

    /// <summary>Which side the docker sidebar collapses to / sits on.</summary>
    [ObservableProperty]
    private bool _sidebarOnRight = true;

    public bool TimelineVisible
    {
        get => Workspace.TimelineVisible;
        set => Workspace.TimelineVisible = value;
    }

    public ObservableCollection<Layer> LayerChoices { get; } = [];

    [ObservableProperty]
    private int _playbackSpeedPercent = 100;

    partial void OnPlaybackSpeedPercentChanged(int value)
    {
        var clamped = Math.Clamp(value, 10, 400);
        if (clamped != value)
        {
            PlaybackSpeedPercent = clamped;
            return;
        }
        if (IsPlaying)
        {
            _clock.Stop();
            _clock.Start(Scene.Fps, clamped);
        }
    }

    public int Fps
    {
        get => Scene.Fps;
        set
        {
            var fps = Math.Clamp(value, 1, 60);
            if (Scene.Fps == fps) return;
            Scene.Fps = fps;
            OnPropertyChanged();
            MarkDocumentEdited();
            if (IsPlaying)
            {
                _clock.Stop();
                _clock.Start(fps, PlaybackSpeedPercent);
            }
        }
    }


    partial void OnActiveLayerIndexChanged(int value)
    {
        // "Carry on from where I stopped" stops being true on another layer.
        _lastStrokeEnd = null;
        PruneStrokeSelection();   // and neither is a line picked on the old one
        NotifyLayerMotion();      // the Motion docker and the ruler follow the active layer (Q305)
        foreach (var row in LayerRows) row.IsActive = row.SceneIndex == value;
        // Pinned only never hides the layer being drawn on (Q227), so which
        // rows the sheet shows depends on which layer that is.
        if (SheetPinnedOnly)
        {
            RebuildSheetRows();
            DropSelectionOffTheSheet();
        }
        SyncLayerSelectionToActive(value);
        OnPropertyChanged(nameof(FrameCells));
        OnPropertyChanged(nameof(TimelineTracks));
        OnPropertyChanged(nameof(TimelineFrameCount));
        OnPropertyChanged(nameof(GraphSeriesList));
        OnPropertyChanged(nameof(ActiveLayerOnion));
        // A different layer can refuse the tool the last one accepted.
        RefreshPointerIntent();
        NotifyActiveLayerCompositing();
        NotifyLayerGating();    // the Layer menu's checkboxes describe the new layer
        RefreshMotionTrail();   // the trail follows the layer being drawn on
        PublishSnapshot();
    }

    [ObservableProperty]
    private int _tweenCount = 3;

    [ObservableProperty]
    private Easing _tweenEasing = Easing.EaseInOut;

    public IReadOnlyList<Easing> EasingChoices { get; } =
        [Easing.Linear, Easing.EaseIn, Easing.EaseOut, Easing.EaseInOut];

    /// <summary>Layer rows for the layer docker and the timeline, topmost layer first.</summary>
    public ObservableCollection<LayerRow> LayerRows { get; } = [];

    /// <summary>The active layer's timeline cells (topmost-first rows carry the rest).</summary>
    public ObservableCollection<FrameCell> FrameCells =>
        LayerRows[LayerRows.Count - 1 - Math.Clamp(ActiveLayerIndex, 0, LayerRows.Count - 1)].Cells;

    /// <summary>How many frames the track timeline spans.</summary>
    public int TimelineFrameCount => Scene.FrameCount;

    /// <summary>
    /// The graph editor's curves: the camera's framing when one exists, and
    /// the measured spacing of the active layer's drawings — the chart the
    /// stroke record makes possible (Q58). Same lifetime as
    /// <see cref="TimelineTracks"/>: a fresh list on every relevant change.
    /// </summary>
    public IReadOnlyList<Lightbox.App.Controls.GraphSeries> GraphSeriesList
    {
        get
        {
            var list = new List<Lightbox.App.Controls.GraphSeries>();
            var n = Scene.FrameCount;

            if (Scene.Camera is { } camera)
            {
                var x = new double[n];
                var y = new double[n];
                var zoom = new double[n];
                var rot = new double[n];
                for (var f = 0; f < n; f++)
                {
                    var framing = CameraOps.At(camera, f, Scene.Width, Scene.Height);
                    x[f] = framing.X;
                    y[f] = framing.Y;
                    zoom[f] = framing.Zoom;
                    rot[f] = framing.RotationDeg;
                }
                var keys = CameraKeyFrames;
                list.Add(new("Camera X", Controls.TrackView.CameraColour, x, keys, Editable: true));
                list.Add(new("Camera Y", Avalonia.Media.Color.Parse("#E8C55F"), y, keys, Editable: true));
                list.Add(new("Zoom", Avalonia.Media.Color.Parse("#4FA3FF"), zoom, keys, Editable: true));
                list.Add(new("Rotation", Avalonia.Media.Color.Parse("#E85FBE"), rot, keys, Editable: true));
            }

            var spacing = new double[n];
            Array.Fill(spacing, double.NaN);
            var spans = Lightbox.Core.Timeline.SpacingChart.Measure(ActiveLayer);
            var spanFrames = new List<int>();
            foreach (var span in spans)
            {
                if (span.Frame >= n) continue;
                spacing[span.Frame] = span.Distance;
                spanFrames.Add(span.Frame);
            }
            list.Add(new("Spacing (measured)", Avalonia.Media.Color.Parse("#2FD1B9"),
                spacing, spanFrames, Editable: false));

            // The intent laid over the measurement: the same travel,
            // redistributed by the easing picked on the X-sheet bar. The gap
            // between the hollow dots and the filled ones is the drawing
            // that misses the ease.
            var intended = new double[n];
            Array.Fill(intended, double.NaN);
            var wantFrames = new List<int>();
            foreach (var span in Lightbox.Core.Timeline.SpacingChart.Intended(ActiveLayer, TweenEasing))
            {
                if (span.Frame >= n) continue;
                intended[span.Frame] = span.Distance;
                wantFrames.Add(span.Frame);
            }
            list.Add(new("Spacing (intended)", Avalonia.Media.Color.Parse("#8FE8DC"),
                intended, wantFrames, Editable: false, Dashed: true));

            SyncGraphLegend(list);
            return list.Where(s => !_hiddenGraphSeries.Contains(s.Name)).ToList();
        }
    }

    /// <summary>
    /// Series the artist switched off in the graph's legend. By name, which
    /// survives the projection rebuilding its lists on every change.
    /// </summary>
    private readonly HashSet<string> _hiddenGraphSeries = [];

    /// <summary>The legend's rows — stable instances, synced by name.</summary>
    public ObservableCollection<GraphLegendItem> GraphLegend { get; } = [];

    internal void SetGraphSeriesShown(string name, bool shown)
    {
        if (shown ? _hiddenGraphSeries.Remove(name) : _hiddenGraphSeries.Add(name))
        {
            OnPropertyChanged(nameof(GraphSeriesList));
        }
    }

    /// <summary>
    /// Keep the legend's rows matching the series that exist, without
    /// replacing instances — a toggle mid-click must not be swapped out from
    /// under the pointer.
    /// </summary>
    private void SyncGraphLegend(IReadOnlyList<Lightbox.App.Controls.GraphSeries> all)
    {
        for (var i = GraphLegend.Count - 1; i >= 0; i--)
        {
            if (all.All(s => s.Name != GraphLegend[i].Name)) GraphLegend.RemoveAt(i);
        }
        foreach (var s in all)
        {
            if (GraphLegend.All(l => l.Name != s.Name))
            {
                GraphLegend.Add(new GraphLegendItem(this, s.Name,
                    new Avalonia.Media.SolidColorBrush(s.Colour), !_hiddenGraphSeries.Contains(s.Name)));
            }
        }
    }

    /// <summary>
    /// The graph editor's dot drag, applied: retime the key when the frame
    /// changed (refusing an occupied destination), then write the dragged
    /// value into whichever channel the series names.
    /// </summary>
    public void EditCameraKey(string series, int fromFrame, int toFrame, double value)
    {
        if (Scene.Camera is not { } camera) return;
        if (CameraOps.KeyAt(camera, fromFrame) is not { } key) return;

        if (toFrame != fromFrame && CameraOps.KeyAt(camera, toFrame) is null)
        {
            key.Frame = toFrame;
        }
        switch (series)
        {
            case "Camera X": key.X = value; break;
            case "Camera Y": key.Y = value; break;
            case "Zoom": key.Zoom = Math.Clamp(value, 0.05, 32); break;
            case "Rotation": key.RotationDeg = value; break;
            default: return;
        }
        RefreshCamera();
        NotifyCameraSurface();
        MarkEditedOutsideTheRecord();
    }

    /// <summary>
    /// The exposure sheet and the camera, projected for the track timeline:
    /// the camera on top (as the reference draws it), then the layers,
    /// topmost first. A fresh list every read — assigning it is what tells
    /// the TrackView to re-render, so it is raised wherever the cels or the
    /// camera change.
    /// </summary>
    public IReadOnlyList<Lightbox.App.Controls.TrackRow> TimelineTracks
    {
        get
        {
            var tracks = new List<Lightbox.App.Controls.TrackRow>();
            if (Scene.Camera is not null)
            {
                var frames = CameraKeyFrames;
                tracks.Add(new Lightbox.App.Controls.TrackRow(
                    "Camera", frames, frames, frames.Select(_ => false).ToList(),
                    Lightbox.App.Controls.TrackKind.Camera));
            }
            tracks.AddRange(PoseTracks());
            foreach (var item in SheetRows)
            {
                if (item is SheetFolderRow folder)
                {
                    tracks.Add(FolderTrack(folder));
                    continue;
                }
                if (item is not LayerRow row) continue;
                var keys = new List<int>();
                var holdEnds = new List<int>();
                var breakdowns = new List<bool>();
                for (var i = 0; i < row.Cells.Count; i++)
                {
                    var cell = row.Cells[i];
                    if (!cell.IsKeyed || cell.IsVirtual) continue;
                    keys.Add(cell.Index);
                    breakdowns.Add(cell.IsBreakdown);
                    // The hold runs until the next drawing (or the sheet's end).
                    var end = cell.Index;
                    for (var j = i + 1; j < row.Cells.Count; j++)
                    {
                        if (row.Cells[j].IsKeyed || row.Cells[j].IsVirtual) break;
                        end = row.Cells[j].Index;
                    }
                    holdEnds.Add(end);
                }
                tracks.Add(new Lightbox.App.Controls.TrackRow(Indented(row.Name, row.Depth), keys, holdEnds, breakdowns));
            }
            return tracks;
        }
    }

    /// <summary>
    /// Whether the armature row is showing its bones. False by default: a
    /// twenty-bone character would otherwise add twenty rows to a timeline
    /// that already carries the layers, and most of them are empty most of the
    /// time (owner's decision, 2026-08-18).
    /// </summary>
    [ObservableProperty]
    private bool _poseRowsExpanded;

    partial void OnPoseRowsExpandedChanged(bool value)
    {
        OnPropertyChanged(nameof(TimelineTracks));
    }

    /// <summary>
    /// The armature's rows: a summary marking every frame any bone is keyed
    /// on, and — while expanded — one row per bone beneath it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Why this exists at all.</b> Poses have keyed themselves at the
    /// playhead since the Bone tool landed, and nothing on screen ever said
    /// so. A key that failed to survive a reload was therefore invisible until
    /// somebody scrubbed onto its frame and noticed the rig standing at rest —
    /// which is exactly how it was reported (2026-08-18). A track that shows
    /// the keys makes a missing one obvious the moment the file opens.
    /// </para>
    /// <para>
    /// Bone rows are named with a leading indent rather than carrying a depth
    /// the painter would have to understand — the bone picker's device (Q81),
    /// for its reason: a flat list of names still shows structure, and the
    /// gutter stays one text draw.
    /// </para>
    /// <para>
    /// Absent, not empty, when there is no rig: a document that never made an
    /// armature shows no armature row, the camera's rule.
    /// </para>
    /// </remarks>
    private List<Lightbox.App.Controls.TrackRow> PoseTracks()
    {
        var rows = new List<Lightbox.App.Controls.TrackRow>();
        if (Doc.Armature is not { Bones.Count: > 0 }) return rows;

        var keys = ArmatureOps.Ordered(Doc.Scene.PoseTrack);
        var all = keys.Select(k => k.Frame).ToList();
        rows.Add(new Lightbox.App.Controls.TrackRow(
            "Armature", all, all, all.Select(_ => false).ToList(),
            Lightbox.App.Controls.TrackKind.Armature,
            HasChildren: true, Folded: !PoseRowsExpanded));
        if (!PoseRowsExpanded) return rows;

        foreach (var (bone, depth, hasChildren) in VisiblePoseBones())
        {
            var mine = keys.Where(k => k.Bones.ContainsKey(bone.Id)).Select(k => k.Frame).ToList();
            rows.Add(new Lightbox.App.Controls.TrackRow(
                new string(' ', 4 * (depth + 1)) + bone.Name,
                mine, mine, mine.Select(_ => false).ToList(),
                Lightbox.App.Controls.TrackKind.Bone,
                HasChildren: hasChildren, Folded: _foldedBones.Contains(bone.Id)));
        }
        return rows;
    }

    /// <summary>
    /// Bones whose fold chevron is closed — their subtrees fold away exactly
    /// as <see cref="PoseRowsExpanded"/> folds the lot. Selection-like state:
    /// a view's memory, never the document's.
    /// </summary>
    private readonly HashSet<string> _foldedBones = [];

    /// <summary>
    /// The bones the timeline shows, in tree order: depth-first from the
    /// roots, siblings in authoring order, folded subtrees skipped.
    /// </summary>
    /// <remarks>
    /// One walk feeds <see cref="PoseTracks"/>, <see cref="BoneOfTrack"/> and
    /// the selection's row lookup, because a second ordering that disagreed
    /// would put a key's ring on a different bone than a drag retimes — the
    /// <see cref="TracksAboveLayers"/> argument, one level down.
    /// </remarks>
    internal List<(Bone Bone, int Depth, bool HasChildren)> VisiblePoseBones()
    {
        var result = new List<(Bone, int, bool)>();
        if (Doc.Armature is not { Bones.Count: > 0 } armature) return result;
        // A parent id pointing at no bone is a root in practice — an orphan
        // hidden by a dangling reference would be a row an artist cannot reach.
        string? ParentOf(Bone b) =>
            b.ParentId is { } p && armature.BoneById(p) is not null ? p : null;
        var byParent = armature.Bones.ToLookup(ParentOf);
        void Walk(string? parentId, int depth)
        {
            foreach (var bone in byParent[parentId])
            {
                var hasChildren = byParent[bone.Id].Any();
                result.Add((bone, depth, hasChildren));
                if (hasChildren && !_foldedBones.Contains(bone.Id)) Walk(bone.Id, depth + 1);
            }
        }
        Walk(null, 0);
        return result;
    }

    /// <summary>
    /// The gutter chevron's click: fold or open the row's subtree. On the
    /// armature summary it is the Bones toggle wearing its tree face.
    /// </summary>
    public void ToggleTrackFold(int trackIndex)
    {
        if (SheetItemAtTrack(trackIndex) is SheetFolderRow folder && !IsPoseTrack(trackIndex))
        {
            ToggleSheetFold(folder);
            return;
        }
        if (!IsPoseTrack(trackIndex)) return;
        if (BoneOfTrack(trackIndex) is { } boneId)
        {
            if (!_foldedBones.Remove(boneId)) _foldedBones.Add(boneId);
            OnPropertyChanged(nameof(TimelineTracks));
            RefreshTimelineSelection();
        }
        else
        {
            PoseRowsExpanded = !PoseRowsExpanded;
        }
    }

    /// <summary>
    /// How many track rows sit above the layers — the camera's, and the
    /// armature's with its bones.
    /// </summary>
    /// <remarks>
    /// One place computes it, because the host routes a drag by comparing a
    /// row index against it, and a second count that disagreed would retime
    /// the wrong thing. Its shape is the reason: the rows above the layers are
    /// optional and independent of each other.
    /// </remarks>
    public int TracksAboveLayers =>
        (Scene.Camera is not null ? 1 : 0) + PoseTracks().Count;

    /// <summary>
    /// The bone a track row stands for, or null when it is the summary row or
    /// not an armature row at all.
    /// </summary>
    public string? BoneOfTrack(int trackIndex)
    {
        if (Doc.Armature is not { Bones.Count: > 0 }) return null;
        var first = (Scene.Camera is not null ? 1 : 0);
        var offset = trackIndex - first - 1; // -1 for the summary row itself
        if (!PoseRowsExpanded || offset < 0) return null;
        var visible = VisiblePoseBones();
        return offset < visible.Count ? visible[offset].Bone.Id : null;
    }

    /// <summary>Whether this track index is the armature summary or one of its bones.</summary>
    public bool IsPoseTrack(int trackIndex)
    {
        if (Doc.Armature is not { Bones.Count: > 0 }) return false;
        var first = (Scene.Camera is not null ? 1 : 0);
        return trackIndex >= first && trackIndex < first + PoseTracks().Count;
    }

    // ---- painting -----------------------------------------------------------

    /// <summary>The keyed frame paint lands on (exposure-sheet: the key at or before the playhead).</summary>
    private Frame? PaintTarget()
    {
        // A mask edit takes every tool with it: the mask's drawing is the
        // target, and there is no exposure to consult — one drawing, held
        // across the whole timeline (Q148).
        if (MaskPaintTarget() is { } mask) return mask;
        var i = ExposureSheet.KeyIndexAtOrBefore(ActiveLayer, CurrentFrameIndex);
        return i < 0 ? null : ActiveLayer.Cels[i].Frame;
    }

    /// <summary>
    /// The frame a mark is about to land on, <b>keying the cel if there is
    /// nothing to land on</b>.
    ///
    /// Clearing every cel on a layer used to make it permanently undrawable:
    /// with no key at or before the playhead, <see cref="PaintTarget"/>
    /// returned null and every tool returned silently. Drawing where there is
    /// no drawing is the ordinary way to start one — every animation tool
    /// auto-keys on the first mark — and silence was the worst part of it.
    ///
    /// The new cel is a separate undo step from the stroke that prompted it,
    /// so one undo takes the mark back and a second takes the cel away.
    /// </summary>
    /// <summary>
    /// The revision of the cel-keying step the last <see cref="PaintTargetOrKey"/>
    /// pushed, or null when it did not have to key anything (B236).
    /// </summary>
    private long? _lastAutoKeyRevision;

    /// <summary>
    /// The revision of the scene-growth step the last <see cref="PaintTargetOrKey"/>
    /// pushed, or null when the playhead was already inside the scene.
    /// </summary>
    /// <remarks>
    /// <b>B236 and Q103 meet here, and the defect is only visible where they
    /// cross.</b> An erasure that rubbed nothing out is not recorded — and
    /// sweeping one across blank canvas *past the end of the scene* both keys a
    /// cel and lengthens the scene. Discarding the key alone would leave the
    /// scene permanently longer for a gesture that, by that rule, did nothing to
    /// nothing. Neither branch could see it: the growth did not exist when the
    /// discard was written, and the discard did not exist when the growth was.
    /// </remarks>
    private long? _lastAutoGrowRevision;

    /// <param name="editsWhatTheHoldShows">
    /// True for a gesture that acts <em>on</em> the held drawing — moving or
    /// deleting selected lines, a transform, a cut, dragging a placement, the
    /// bucket, blur and smudge, an alpha-locked layer (see <c>HoldDrawing</c>). Such
    /// a gesture keys a copy whatever <see cref="DrawingOnAHold"/> says,
    /// because on a blank drawing it would have nothing to act on (B206,
    /// B207). False, the default, for a mark: the setting decides whether the
    /// new drawing starts blank (Q197) or from a copy.
    /// </param>
    private Frame? PaintTargetOrKey(bool editsWhatTheHoldShows = false)
    {
        // Both bookkeeping resets first, so an early return below cannot leave
        // either pointing at a step from a previous gesture.
        _lastAutoKeyRevision = null;
        _lastAutoGrowRevision = null;
        if (ActiveLayer is null) return null;
        // A mask never auto-keys and never grows the scene: it exists exactly
        // when the edit mode is on, one drawing for the whole timeline.
        if (MaskPaintTarget() is { } mask) return mask;
        // Q103. The playhead may stand past the end of the scene, where scrubbing
        // authored nothing; this is the edit that lands, so the scene grows to
        // reach it. The cels the growth adds are holds, so a drawing made at
        // frame twenty on a five-frame scene holds drawing five across the gap —
        // which is what an artist dragging the playhead out and drawing means.
        EnsureSceneReachesPlayhead();
        if (ActiveLayer is not { } layer || layer.Cels.Count == 0) return null;
        var here = Math.Clamp(CurrentFrameIndex, 0, layer.Cels.Count - 1);
        // A cel that holds an earlier drawing is not a drawing of its own. What
        // happens when you mark on one is the single most consequential
        // decision the timeline makes, so it is a setting rather than a
        // hard-coded answer — see DrawingOnAHold.
        var holding = layer.Cels[here].Frame is null;
        if (!holding || DrawingOnAHold == HoldDrawing.EditTheHeldDrawing)
        {
            if (PaintTarget() is { } existing) return existing;
        }
        var index = here;
        var layerId = layer.Id;
        // Q197: a mark starts a blank drawing by default — the next sheet of
        // paper, with the onion skin showing the one before. The copy is the
        // other choice of the same setting, for an artist who works by
        // modifying the last drawing, and it is also what every edit OF the
        // held drawing gets regardless (see the parameter): moving lines on a
        // blank page would have no lines to move. A layer with no key at all
        // starts from nothing either way, which is the ordinary way to start
        // one. One class, so the layer's kind decides nothing here.
        //
        // An eraser on a hold in blank mode erases nothing, and B236 below
        // takes the key back with it, so the hold survives untouched.
        var blank = !editsWhatTheHoldShows && DrawingOnAHold == HoldDrawing.StartABlankDrawing;
        var fresh = blank ? new Frame() : KeyedCopyOf(PaintTarget());
        // B236: remembered so a gesture that turns out to have changed nothing
        // can take the key back with it. Sweeping an eraser across a hold and
        // hitting no ink would otherwise break the hold and add a drawing to
        // the exposure sheet — a bigger surprise than the stray stroke, and one
        // an artist is far less likely to spot.
        _lastAutoKeyRevision = _editor.NextRevision;
        // B415: an exchange. Each direction puts in what the other took out, so
        // a redo restores the drawing as undo found it, not as it was made: the
        // object made here can still hold strokes a later undo removed from a
        // copy of it.
        Frame? other = fresh;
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
        return PaintTarget();
    }

    /// <summary>The keying and growth steps one <see cref="PaintTargetOrKey"/> pushed.</summary>
    private readonly record struct AutoKey(long? Key, long? Grow);

    /// <summary>
    /// What the last <see cref="PaintTargetOrKey"/> pushed, for a gesture that
    /// spans several calls (a pen path, a type session) and has to remember it
    /// past the next one, which resets the fields.
    /// </summary>
    private AutoKey LastAutoKey => new(_lastAutoKeyRevision, _lastAutoGrowRevision);

    /// <summary>
    /// Take back the key, and the scene growth, that a gesture pushed and then
    /// recorded nothing on — B236's rule, for every tool that keys at the press.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Q197 is what made this more than the eraser's problem.</b> When a
    /// keyed hold started from a copy, a shape-tool click with no drag left a
    /// stray drawing on the timeline that looked like the one before. With the
    /// blank default the same click empties the frame on screen, which reads as
    /// the app losing the drawing — so every gesture that can key and then
    /// decline (a shape or gradient click with no drag, a cancelled gradient,
    /// a fill with nothing to fill, type with no letters, a stroke cut off by
    /// playback) hands its key back. The pen does not key until its line is
    /// written, so it has nothing to hand back.
    /// </para>
    /// <para>
    /// Newest first: the growth was pushed before the keying, and a step is
    /// discarded by revision, so unwinding in the order they landed would
    /// leave the later one sitting on a document the earlier one has already
    /// taken back. <see cref="DocumentEditor.DiscardStep"/> only ever pops the
    /// newest step, so a key that something has since built on stays.
    /// </para>
    /// </remarks>
    private void TakeBackUnusedKey(AutoKey? keyed = null)
    {
        var (key, grow) = keyed ?? LastAutoKey;
        if (key is { } k) _editor.DiscardStep(k);
        if (grow is { } g) _editor.DiscardStep(g);
        _lastAutoKeyRevision = null;
        _lastAutoGrowRevision = null;
    }

    private static Cel? CelIn(Doc doc, string layerId, int index)
    {
        var layer = doc.Scene.Layers.FirstOrDefault(l => l.Id == layerId);
        return layer is not null && index < layer.Cels.Count ? layer.Cels[index] : null;
    }

    /// <summary>
    /// The drawing a keyed hold starts from: everything the hold was showing —
    /// strokes, baseline pixels and placements — under a fresh frame id.
    /// </summary>
    /// <remarks>
    /// Not <c>DocumentEditor.CloneFrame</c>, which leaves placements behind (a
    /// recorded decision about duplicating a frame in time). Keying a hold
    /// <em>from a copy</em> is a promise that the picture does not change — an
    /// edit of the held drawing always makes that promise, and a mark makes it
    /// when the artist chose "Start from a copy" (Q197) — and a placement that
    /// vanished from the cel under the first mark would break it. Fresh ids
    /// on the frame and its strokes, because two frames sharing them would
    /// cross their cached renders; placement ids survive the copy
    /// (<see cref="SymbolPlacement.Clone"/>), which is what lets a drag that
    /// keyed the cel keep hold of the placement it grabbed.
    /// <para>
    /// <b>B406: and its sockets and collision boxes.</b> The frame was showing
    /// them through the hold, and an export read them there; a key that left
    /// them behind took them off this frame under the first touch — a transform,
    /// a mark, a pose bake — with nothing on screen to say so. Both are records
    /// of immutable values, so a new dictionary over them is a whole copy.
    /// </para>
    /// </remarks>
    private static Frame KeyedCopyOf(Frame? held) => held is null ? new Frame() : new Frame
    {
        Role = held.Role,
        PngBase64 = held.PngBase64,
        Strokes = held.Strokes.Select(s => s.Clone()).ToList(),
        Placements = held.Placements?.Select(p => p.Clone()).ToList(),
        Anchors = held.Anchors is null ? null : new Dictionary<string, AnchorPoint>(held.Anchors),
        Shapes = held.Shapes is null ? null : new Dictionary<string, ShapeBox>(held.Shapes),
    };

    /// <summary>
    /// Make the playhead's frame a real one, growing the scene when it is past
    /// the end. One undoable step of its own, like the keying it precedes.
    /// </summary>
    /// <remarks>
    /// Called by the edits that land, never by navigation — scrubbing past the
    /// end must author nothing, which is the same line B206 and B207 drew
    /// between picking and editing.
    /// </remarks>
    private void EnsureSceneReachesPlayhead()
    {
        if (CurrentFrameIndex < Scene.FrameCount) return;
        var to = CurrentFrameIndex;
        var revision = _editor.NextRevision;
        if (_editor.GrowToInclude(to))
        {
            _lastAutoGrowRevision = revision;
            AiStatus = $"Scene extended to {to + 1} frames.";
        }
    }

    /// <summary>
    /// Key a held cel because an edit is about to land on it, translating
    /// stroke ids from the drawing it was borrowing to the copy's own. Returns
    /// the drawing to write to, and rewrites <paramref name="ids"/> in place.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Reading a stroke and writing one are different questions, and B207
    /// was the gap between them.</b> Picking must never author a cel —
    /// <see cref="PickableStrokes"/> says so and is right — but an edit that
    /// actually lands has to key, or it rewrites the drawing the hold borrows
    /// and the change appears on the earlier frame. So the resolution happens
    /// here, at the commit, rather than at the pick.
    /// </para>
    /// <para>
    /// <b>The translation is needed because the copy's strokes carry fresh
    /// ids</b>, which is the rule <see cref="Frame.Clone"/> documents: a
    /// snapshot keeps ids so undo can restore what was there, and a duplicate
    /// of a drawing an artist can see gets new ones. Position in the list is
    /// the bridge — <c>KeyedCopyOf</c> copies in order — and it is exact
    /// rather than a heuristic for the same reason.
    /// </para>
    /// <para>
    /// Returns the held drawing unchanged when the cel already has one of its
    /// own, which is the ordinary case and costs one reference comparison.
    /// </para>
    /// </remarks>
    private Frame? KeyHeldCelForStrokeEdit(IList<string> ids)
    {
        if (PaintTarget() is not { } held) return null;
        var indices = new int[ids.Count];
        for (var i = 0; i < ids.Count; i++)
        {
            indices[i] = held.Strokes.FindIndex(s => s.Id == ids[i]);
        }
        if (PaintTargetOrKey(editsWhatTheHoldShows: true) is not { } target) return null;
        if (ReferenceEquals(target, held)) return target; // not a hold: nothing to translate
        for (var i = 0; i < ids.Count; i++)
        {
            var at = indices[i];
            if (at >= 0 && at < target.Strokes.Count) ids[i] = target.Strokes[at].Id;
        }
        return target;
    }

    /// <summary>Get placements from the current frame for selection feedback.</summary>
    /// <remarks>
    /// A read, so it must never author a cel — the canvas calls it while
    /// drawing the selection chrome and while hit-testing a press. It used to
    /// go through <c>PaintTargetOrKey</c>, which meant drawing a frame with a
    /// selection on a hold keyed the cel; under Q197's blank default that
    /// would have emptied the cel on screen. On a hold this returns the held
    /// drawing's placements, and a drag that actually moves one keys a copy
    /// then (placement ids survive the copy).
    /// </remarks>
    public IReadOnlyList<SymbolPlacement>? GetCurrentFramePlacements()
    {
        if (PaintTarget() is Frame frame && frame.Placements is not null)
            return frame.Placements.AsReadOnly();
        return null;
    }

    /// <summary>One pointer sample in document space.</summary>
    /// <summary>
    /// One pointer sample on its way from the control to the stroke: position,
    /// pressure, and the pen axes when they were recorded.
    /// </summary>
    /// <remarks>
    /// The three optional axes ride here rather than being fetched later
    /// because they exist only at capture time — tilt is on the pointer event
    /// and speed is measured between two of them, so nothing downstream could
    /// reconstruct either.
    /// </remarks>
    public readonly record struct PointerSample(
        double X,
        double Y,
        double Pressure,
        double? TiltX = null,
        double? TiltY = null,
        double? Speed = null);

    /// <summary>
    /// Live report of what the OS delivers while drawing, shown on the
    /// Pen-pressure settings page. "Pen detected — pressure 0.63" means
    /// the tablet works; a Mouse report from a pen means the tablet driver
    /// isn't exposing the pen to Windows Ink (enable "Windows Ink" in the
    /// Huion/Wacom driver settings).
    /// </summary>
    [ObservableProperty]
    private string _penDiagnostic = "No input seen yet — draw a stroke.";

    // Live-preview state: a persistent copy of the target frame that only the
    // NEW segment of the stroke gets stamped into per pointer event — this is
    // what keeps painting O(stroke length) instead of O(length²).
    // Whole-stroke dab accumulator, WITHOUT the stroke's opacity — the
    // compositor lays it over the layer and applies opacity once, so a
    // self-crossing stroke looks the same live as committed. Pooled across
    // strokes: at 4K this bitmap is 33 MB, far too big to allocate per stroke.

    // Region of the scratch actually touched by the current stroke, so
    // pen-up can clear just that much instead of the whole canvas.

    // Blur brushes read the canvas underneath them, so they cannot be
    // composited from a separate scratch — they keep the copy-based path.












    // ---- live post-processing (medium, wet edge, texture, granulation) --------
    //
    // These are STROKE-GLOBAL: the wet edge is derived from the whole
    // silhouette and the fluid lattice flows across the whole wet area, so
    // running them per segment would rim and pool each segment separately —
    // visibly wrong, and not what commits. They have to be recomputed over the
    // whole stroke so far, which at 45–143 ms on a 4K canvas cannot happen on
    // every pointer event.
    //
    // So: raw dabs go into _live.Scratch immediately (2 ms, the pen never
    // lags), and a full render of the stroke-so-far lands in _live.PostScratch
    // as often as its own measured cost allows. The compositor shows the
    // rendered one when it exists. The artist sees the true mark converging a
    // fraction behind the tip rather than seeing flat dabs until pen-up, which
    // is how wet media behave in every tool that has them.

    /// <summary>How many times the live post-process has rendered. Tests only.</summary>
    internal int LivePostPasses { get; private set; }

    /// <summary>Total milliseconds spent in those passes. Tests only.</summary>
    internal double LivePostTotalMs { get; private set; }

    /// <summary>The most expensive single pass, for the render report (B189).</summary>
    internal double LivePostWorstMs { get; private set; }

    /// <summary>
    /// Pixels in the largest single pass, against the mark it belonged to
    /// (B313). Tests only.
    /// </summary>
    /// <remarks>
    /// An area rather than a duration, because the thing B313 changes is how
    /// much of the mark a pass reads and a wall-clock figure on a loaded
    /// machine cannot tell "reads less" from "ran while nothing else did".
    /// </remarks>
    internal long LivePostWorstPixels { get; private set; }

    /// <summary>The largest the whole mark got while passes were running.</summary>
    internal long LivePostWorstMarkPixels { get; private set; }

    /// <summary>
    /// How long a queued pass waited before it started, and how much of the
    /// mark it then read (B313's follow-up).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Two numbers because the report could not tell two faults apart.</b>
    /// A capture showing one pass per seven pointer events, with each pass
    /// measured under a millisecond, has either of two causes and they want
    /// opposite fixes: the pass is <em>starved</em> — posted at Background,
    /// which Avalonia runs below Input, so continuous drawing outranks it,
    /// which is B312's lesson in a different file — or it is <em>not
    /// band-local</em> after all and each one is doing far more work than the
    /// bench says.
    /// </para>
    /// <para>
    /// The wait separates them. A long wait with a small rect is starvation; a
    /// short wait with a mark-sized rect is the band never engaging.
    /// </para>
    /// </remarks>
    internal double LivePostWaitTotalMs { get; private set; }

    /// <summary>The longest a queued pass waited before starting.</summary>
    internal double LivePostWaitWorstMs { get; private set; }

    /// <summary>How many passes the wait was measured over.</summary>
    internal int LivePostWaits { get; private set; }

    /// <summary>Pass rect area summed, against the mark area summed.</summary>
    internal long LivePostPixels { get; private set; }

    /// <summary>The mark's area at each of those passes, summed.</summary>
    internal long LivePostMarkPixels { get; private set; }

    /// <summary>When the outstanding pass was posted, for the wait above.</summary>
    private long _postQueuedAt;

    /// <summary>The mark's area at the pass currently in flight.</summary>
    private long _passMarkPixels;

    /// <summary>
    /// The band the slowest pass ran over, and the mark it was part of.
    /// </summary>
    /// <remarks>
    /// <b>An average band says nothing about the pass an artist feels.</b> The
    /// report shows a band averaging 3.2% of the mark beside a worst pass of
    /// 393 ms, and those two cannot both be typical. Recording the geometry of
    /// the <em>slowest</em> pass rather than the largest answers the question
    /// that matters: was it slow because it was big, or slow for some other
    /// reason entirely.
    /// </remarks>
    internal int LivePostWorstMsWidth { get; private set; }

    /// <summary>Height of that same band.</summary>
    internal int LivePostWorstMsHeight { get; private set; }

    /// <summary>The mark's area when that slowest pass ran.</summary>
    internal long LivePostWorstMsMarkPixels { get; private set; }

    /// <summary>
    /// The longest the stroke's provisional tail got — dabs re-stamped every
    /// pointer event because their positions have not settled.
    /// </summary>
    /// <remarks>
    /// The suspected reason a FAST stroke costs more than a slow one: the tail
    /// is what stabilisation has not finished moving, so the faster the hand,
    /// the more of the mark is still provisional, and the more of it every pass
    /// has to redo. If this stays small while passes are slow, that theory is
    /// dead and the cost is somewhere else.
    /// </remarks>
    internal int LiveWorstProvisionalTail { get; private set; }

    /// <summary>
    /// Dabs stamped once and left alone, per pointer event (B322 attempt 6).
    /// </summary>
    /// <remarks>
    /// <b>The stamp path reports one mean and one worst, and that is not enough
    /// to see a leak in it.</b> `stamping the dabs` was 4.8 ms against a pen
    /// delivering every 5.46 ms, which is near saturation, and nothing said
    /// whether that is a fixed cost per event or one that grows with the mark.
    /// The same single-number blindness is what let B322's fourth attempt
    /// restamp the whole stroke per publish while every test passed: a mean
    /// cannot show you that a cost is proportional to something.
    /// </remarks>
    /// <summary>
    /// The per-event stamp, split into the work that is bounded by the dabs and
    /// the work that is bounded by the tail RECTANGLE (B189).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The dab count is not the cost, and that is why B189 has resisted
    /// measurement.</b> An event stamps a bounded number of dabs — B321 pinned
    /// the provisional tail at exactly 2.0 events at every pen speed — but it
    /// also performs <b>three bitmap copies over the tail rectangle</b>: restore
    /// the coverage backup, restore the scratch backup, and take a fresh backup
    /// for the next event. Those are area work, and the tail rectangle spans the
    /// distance the pen covered in those two events, so <b>it grows with pen
    /// speed while the dab count does not</b>.
    /// </para>
    /// <para>
    /// That is the shape the owner reports: long fast strokes stall, short ones
    /// are close to fine. Counting dabs cannot see it; the gap attribution put
    /// 94% of a 1221 ms silence inside the stamp, and this is where inside.
    /// </para>
    /// </remarks>
    /// <summary>
    /// Put a lent tail back, without copying the backup buffer to do it (B189).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>This was <c>SKImage.FromBitmap</c>, and that copies.</b> The backup
    /// buffer is sized to the <em>largest tail the stroke has ever seen</em> and
    /// never shrinks, so once one fast segment has grown it, every later event
    /// copied all of it — including the slow segments that needed a fraction.
    /// The measurement that found it: restoring cost <b>1.08 ms</b> a median
    /// event against <b>0.06 ms</b> to back the same rectangle up, an eighteen-
    /// fold asymmetry for work that ought to be symmetric.
    /// </para>
    /// <para>
    /// <b>The backup path had already learned this and said so.</b> Ten lines
    /// down: <em>"SKImage.FromBitmap on the whole scratch sets up a 33 MB image
    /// at 4K, every pointer event, to read back a region a few hundred pixels
    /// across."</em> That lesson was applied to the copy out and not to the copy
    /// back. <c>PeekPixels</c> wraps the pixels where <c>FromBitmap</c>
    /// duplicates them, and the source rectangle already bounds what is read.
    /// </para>
    /// </remarks>
    private static void RestoreTail(SKCanvas canvas, SKBitmap backup, SKRectI where)
    {
        using var pixels = backup.PeekPixels();
        using var restore = pixels is null ? null : SKImage.FromPixels(pixels);
        if (restore is null) return;

        using var src = new SKPaint { BlendMode = SKBlendMode.Src };
        canvas.DrawImage(
            restore,
            new SKRect(0, 0, where.Width, where.Height),
            new SKRect(where.Left, where.Top, where.Right, where.Bottom),
            src);
        canvas.Flush();
    }

    private static double Ms(long since) =>
        (System.Diagnostics.Stopwatch.GetTimestamp() - since) * 1000.0
        / System.Diagnostics.Stopwatch.Frequency;

    /// <summary>
    /// The scale the footprint was last actually accumulated at (B189).
    /// </summary>
    /// <remarks>
    /// Recorded rather than re-derived at report time, because it is fixed when
    /// the stroke begins and the artist can zoom afterwards — asking
    /// <c>LiveFootprintScale.For(ComposeScale)</c> when the file is written
    /// would answer for a view that was not the one the dabs were stamped
    /// under. The tip's arm is recorded for the same reason and cost a day
    /// before it was (B322).
    /// </remarks>
    internal double LiveFootprintScaleUsed { get; private set; } = 1.0;

    /// <summary>
    /// The settle tolerance the current brush is getting, in document pixels
    /// (B189).
    /// </summary>
    /// <remarks>
    /// Zero means the exact rule — this brush has a dynamic seeded from the
    /// dab's position, so a sub-pixel move can throw a dab ten pixels away and
    /// nothing may be settled early. See <c>BrushEngine.SettleTolerance</c>.
    /// </remarks>
    internal double LiveSettleTolerance { get; private set; }

    /// <summary>
    /// Dabs an event settled that the exact rule would have re-stamped (B189).
    /// </summary>
    /// <remarks>
    /// <b>The saving, per event, rather than a claim about it.</b> Offline this
    /// takes a thirty-event stroke's re-stamping from 45 dabs to 6 at size 500
    /// and from 320 to 49 at size 70, with not one pixel of the preview
    /// differing — because <c>Densify</c> looks one point ahead, so the exact
    /// rule holds a dab provisional for one event after it has already stopped
    /// moving.
    /// </remarks>
    internal Services.Tally LiveSettledEarly { get; } = new();

    /// <summary>Colour dabs into the scratch, per event (B189).</summary>
    internal Services.Tally StampColourMs { get; } = new();

    /// <summary>
    /// The SECOND walk over the same dabs: the footprint accumulation (B189).
    /// </summary>
    /// <remarks>
    /// <b>A footprint is a running maximum of the tip's coverage</b>, kept so a
    /// soft brush can be capped to it (Q157, B293, B299) — and it is built by
    /// walking the same dabs again into a second document-sized buffer. Timed
    /// apart because if it is half the stamp then the lever for B189 is this
    /// buffer rather than the brush, and the report has been quoting a per-dab
    /// cost that silently included both walks.
    /// </remarks>
    internal Services.Tally StampFootprintMs { get; } = new();

    internal Services.Tally StampRestoreMs { get; } = new();

    /// <inheritdoc cref="StampRestoreMs"/>
    internal Services.Tally StampSettledMs { get; } = new();

    /// <inheritdoc cref="StampRestoreMs"/>
    internal Services.Tally StampBackupMs { get; } = new();

    /// <inheritdoc cref="StampRestoreMs"/>
    internal Services.Tally StampTailMs { get; } = new();

    /// <summary>The tail rectangle's area in megapixels, per event (B189).</summary>
    internal Services.Tally StampTailMpx { get; } = new();

    internal Services.Tally LiveStampSettled { get; } = new();

    /// <summary>
    /// Dabs re-stamped every event because they are still provisional, per
    /// event (B322 attempt 6).
    /// </summary>
    /// <remarks>
    /// <b>This is the number the code beside it has been guessing about.</b> The
    /// comment where the tail is counted says it is *"suspected to grow with pen
    /// speed, which would make a fast stroke cost more per event than a slow one
    /// for reasons nothing else in the report explains"* — a suspicion recorded
    /// in 2026 and never measured, because only the worst was kept and one
    /// sample cannot show a distribution. A median far below the p90 means the
    /// tail spikes on fast strokes and the stamp is not bounded work; the two
    /// close together means it is, and the fast-stroke cost is elsewhere.
    /// </remarks>
    internal Services.Tally LiveStampProvisional { get; } = new();

    /// <summary>
    /// Pixels the pending band covered when the pass was asked for, and when it
    /// actually began (B331).
    /// </summary>
    /// <remarks>
    /// <b>The pair exists because neither number alone can say which way the
    /// loop runs.</b> `PostPending` accumulates every dirty region until a pass
    /// consumes it, and the pass waits to be dispatched behind the artist's own
    /// events. If the band is already the whole mark when it is queued, the
    /// wait is not what made it large. If it is small when queued and large when
    /// it starts, the wait is the cause and the pass being slow is the
    /// consequence rather than the other way round. B331 is filed deliberately
    /// without that answer.
    /// </remarks>
    internal Services.Tally LiveBandAtQueue { get; } = new();

    /// <summary>The same band, measured when the pass began.</summary>
    internal Services.Tally LiveBandAtStart { get; } = new();

    private static double AreaOf(SKRectI? r) =>
        r is { } b && b.Width > 0 && b.Height > 0 ? (double)b.Width * b.Height : 0;

    /// <summary>
    /// Events that took the whole-mark route, which has no settled/provisional
    /// split for the shape above to describe (B322 attempt 6).
    /// </summary>
    /// <remarks>
    /// <b>Here so the report can say what it did NOT measure.</b> A silhouette
    /// brush stamps its mark in one piece and returns long before the per-dab
    /// bookkeeping; without this counter the shape would be a median over
    /// whatever minority of events took the other route, printed with no hint
    /// that most of the session is missing from it. That is the failure this
    /// session already made once, when a tip line's silence meant both "never
    /// drawn" and "never applicable" and was read as the second.
    /// </remarks>
    internal int LiveStampWholeMarkEvents { get; private set; }

    /// <summary>
    /// Dabs the live stroke produced, so a test can check the counters above
    /// against the thing they are counting (B322 attempt 6).
    /// </summary>
    /// <remarks>
    /// Exposed for the conservation check in <c>StampShapeAccountingTests</c>:
    /// every dab settles exactly once, so the settled counts must sum to this.
    /// A counter left after an early return, or reading a stale index, breaks
    /// that sum and nothing else in the suite would notice.
    /// </remarks>
    internal int LiveDabCountForTest => _live.Dabs?.Count ?? 0;

    /// <summary>How many strokes this session committed by promoting the live mark rather than replaying the record.</summary>
    internal int PromotedStrokes { get; private set; }

    /// <summary>
    /// The live mark, held across the moment the live state is cleared: a copy
    /// of the stroke's region of the scratch, and the dabs it was stamped from.
    /// </summary>
    private sealed class LiveMark(SKBitmap pixels, SKRectI region, List<BrushEngine.Dab> dabs) : IDisposable
    {
        public SKBitmap Pixels { get; } = pixels;
        public SKRectI Region { get; } = region;
        public List<BrushEngine.Dab> Dabs { get; } = dabs;
        public void Dispose() => Pixels.Dispose();
    }

    /// <summary>
    /// Copy out the stroke's region of the live mark if it is complete and is
    /// the kind of mark a replay reproduces exactly; null otherwise, and the
    /// commit stamps the record as it always has.
    /// </summary>
    private LiveMark? TakeLiveMark(Stroke stroke)
    {
        WhyReplayed = null;
        LiveMark? No(string why)
        {
            WhyReplayed = why;
            return null;
        }

        if (!BrushEngine.PromotesAtPenUp(stroke)) return No("not a kind of stroke that is kept");
        if (PaperHasMoved) return No("the paper moved");
        // A document too large for the replay's plane is replayed in another
        // frame of reference, and the live mark is then not the replay.
        if (!BrushEngine.ReplaysInDocumentSpace(Scene.Width, Scene.Height)) return No("document too large for the plane");
        if (BrushEngine.WritesTheLayerItself(stroke))
        {
            if (_live.SettledDabChanged) return No($"a settled dab changed ({_live.WhySettledDabChanged})");
            // A rewetting stroke, a smudge or a blur: the working copy of the layer
            // holds the result - rendered rectangle by rectangle from the layer as
            // it was (Q255), or stamped dab range by dab range as a replay stamps it.
            if (_live.Composite is not { } composite || _live.EffectDabs is not { Count: > 0 } wetDabs)
            {
                return No("nothing was worked into the layer live");
            }
            var layerInfo = new SKImageInfo(composite.Width, composite.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
            var wetRegion = stroke.Brush.Wet is null
                ? BrushEngine.RangeBounds(wetDabs, 0, stroke.Brush, layerInfo) ?? SKRectI.Empty
                : WetBleed.Bounds(wetDabs, 0, wetDabs.Count, stroke.Brush, composite.Width, composite.Height);
            if (wetRegion.Width <= 0 || wetRegion.Height <= 0) return No("the stroke is off the paper");
            return CopyRegion(composite, wetRegion) is { } wet ? new LiveMark(wet, wetRegion, [.. wetDabs]) : No("the copy failed");
        }
        if (_live.SettledDabChanged) return No($"a settled dab changed ({_live.WhySettledDabChanged})");
        if (_live.Dabs is not { Count: > 0 } dabs) return No("nothing was stamped live");

        var brush = stroke.Brush;
        SKBitmap? source;
        if (BrushEngine.NeedsBandFinish(brush))
        {
            // The finish is applied in place as the pen moves; it has to have
            // seen every dab, and a footprint has to be at the scale the record
            // replays with.
            if (_live.PostStampedDabs != dabs.Count)
            {
                return No($"the finish had seen {_live.PostStampedDabs} of {dabs.Count} dabs");
            }
            if (BrushEngine.NeedsFootprintCap(brush)
                && (_live.Coverage is null || _live.CoverageScale != BrushEngine.CeilingScale(brush)))
            {
                return No("the ceiling was kept at another scale");
            }
            source = _live.PostScratch;
        }
        else if (BrushEngine.DrawsAsOneSilhouette(brush))
        {
            source = _live.Scratch;
        }
        else
        {
            source = _live.Scratch;
        }
        if (source is null) return No("no live buffer");

        var info = new SKImageInfo(Scene.Width, Scene.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
        if (BrushEngine.CommitRegion(stroke, info) is not { } reach) return No("the stroke reaches nothing");
        var region = SKRectI.Intersect(reach, new SKRectI(0, 0, source.Width, source.Height));
        if (region.Width <= 0 || region.Height <= 0) return No("the stroke is off the paper");
        return CopyRegion(source, region) is { } pixels ? new LiveMark(pixels, region, dabs) : No("the copy failed");
    }

    /// <summary>
    /// Why the last stroke's pen-up rendered the record instead of keeping the
    /// live mark; null when it was kept. In the perf log as
    /// <c>commit.replayed</c>, because a stroke that is silently replayed is
    /// the stall this path exists to remove and the lab only showed that it
    /// happened, not why.
    /// </summary>
    internal string? WhyReplayed { get; private set; }

    /// <summary>Where two walks of the same stroke first disagree, for <see cref="WhyReplayed"/>.</summary>
    private static string DescribeDifference(IReadOnlyList<BrushEngine.Dab> live, IReadOnlyList<BrushEngine.Dab> record)
    {
        var shared = Math.Min(live.Count, record.Count);
        var at = 0;
        while (at < shared && live[at].Equals(record[at])) at++;
        if (at == shared) return $"the record walks to {record.Count} dabs, {live.Count} were drawn";
        var a = live[at];
        var b = record[at];
        var what = a.Pos != b.Pos ? $"moved {Math.Sqrt(Math.Pow(a.Pos.X - b.Pos.X, 2) + Math.Pow(a.Pos.Y - b.Pos.Y, 2)):0.###} px"
            : !a.Pressure.Equals(b.Pressure) ? "pressure"
            : !a.Heading.Equals(b.Heading) ? "heading"
            : "load";
        return $"dab {at} of {live.Count} drawn / {record.Count} recorded differs: {what}";
    }

    /// <summary>
    /// The pixels the live path holds for the stroke in hand — the finished
    /// mark when a cap or pass has produced one, the raw dabs otherwise —
    /// before opacity, blend, clip and alpha lock. What pen-up would promote
    /// (docs/DESIGN-paint-path.md); null between strokes.
    /// </summary>
    internal SKBitmap? LiveMarkSource
    {
        get
        {
            if (_strokeBuilder.Current is null) return null;
            PrepareLiveMark();
            return _live.PostStampedPoints > 0 && _live.PostScratch is { } finished ? finished : _live.Scratch;
        }
    }

    /// <summary>
    /// Stamp the unsettled tail of the live stroke, if it is owed: back up what
    /// is under it, then lay the dabs past the settled prefix - ink, and the
    /// footprint for a brush that keeps one. Called when the mark is about to
    /// be looked at, so a tail is stamped once per look instead of once per
    /// pointer event; the next event takes it back as it always did
    /// (<see cref="RestoreTail"/>).
    /// </summary>
    private void StampLiveTail()
    {
        if (_live.TailOwed is not { } owedRect) return;
        _live.TailOwed = null;
        if (_live.TailRegion is not null) return; // already down
        if (_strokeBuilder.Current is not { } live || _live.Dabs is not { } dabs || _live.ScratchCanvas is null) return;

        SKRectI? owed = owedRect;
        var info = new SKImageInfo(Scene.Width, Scene.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
        var carriesFootprint = BrushEngine.NeedsFootprintCap(live.Brush)
            && _live.CoverageCanvas is not null
            && _live.Coverage is not null;
        using var mixPixels = live.Brush.Mixing is null ? null : _live.Scratch?.PeekPixels();
        using var mixBeneath = mixPixels is null ? null : _live.MixBeneath?.PeekPixels();
        var mixGround = mixPixels is null
            ? default
            : new BrushEngine.MixGround(mixPixels, mixBeneath, default, _live.ScratchCanvas.TotalMatrix);

        var backupAt = System.Diagnostics.Stopwatch.GetTimestamp();
        if (owed is { } tail && _live.Scratch is not null)
        {
            _live.ScratchCanvas.Flush();
            if (_live.TailBackup is null
                || _live.TailBackup.Width < tail.Width || _live.TailBackup.Height < tail.Height)
            {
                _live.TailBackup?.Dispose();
                _live.TailBackup = new SKBitmap(new SKImageInfo(
                    Math.Max(tail.Width, 64), Math.Max(tail.Height, 64),
                    SKColorType.Rgba8888, SKAlphaType.Premul));
            }
            // A real copy, not a subset view. SKBitmap.ExtractSubset hands back a bitmap
            // that SHARES the source's pixels, so using it as the backup made it track the
            // scratch and the rollback a no-op — the tail accumulated instead of being
            // taken back, which measured as the live mark 9% heavier than the commit.
            //
            // The subset is taken FIRST and only then wrapped, which is the same trap
            // PostProcessDabs records: SKImage.FromBitmap on the whole scratch sets up a
            // 33 MB image at 4K, every pointer event, to read back a region a few hundred
            // pixels across.
            using (var region = new SKBitmap())
            {
                if (_live.Scratch.ExtractSubset(region, tail))
                {
                    using var pixels = region.PeekPixels();
                    using var view = pixels is null ? null : SKImage.FromPixels(pixels);
                    if (view is not null)
                    {
                        using var into = new SKCanvas(_live.TailBackup);
                        using var src = new SKPaint { BlendMode = SKBlendMode.Src };
                        into.DrawImage(view, 0, 0, src);
                        into.Flush();
                        _live.TailRegion = tail;
                    }
                }
            }

            // The backup is area work over the tail rectangle, which spans the
            // distance the pen covered in two events — so it grows with SPEED
            // while the dab count does not. Timed apart from the dabs for
            // exactly that reason.
            StampBackupMs.Add(Ms(backupAt));
            StampTailMpx.Add(tail.Width * (double)tail.Height / 1_000_000.0);
            var tailAt = System.Diagnostics.Stopwatch.GetTimestamp();
            if (mixPixels is not null)
            {
                // From the checkpoint, and the result is dropped: the tail is on
                // loan and re-stamped from the same carry next event.
                BrushEngine.StampMixedDabRange(
                    _live.ScratchCanvas, live, dabs, _live.StableDabs, dabs.Count, mixGround, _live.MixCarry,
                    _live.MixDeposits, paperOrigin: PaperCorner);
            }
            else
            {
                BrushEngine.StampDabRange(_live.ScratchCanvas, live, dabs, _live.StableDabs, dabs.Count, paperOrigin: PaperCorner);
            }
            // Counted HERE and not from the tail's size below, because the tail
            // is only re-stamped when RangeBounds gives it a rectangle. Counting
            // `dabs.Count - StableDabs` regardless would report work that did not
            // happen — the same shape of error as measuring a range in one unit
            // and subtracting it in another (B329).
            _live.ScratchCanvas.Flush();
            StampTailMs.Add(Ms(tailAt));

            // 3b. The footprint's own copy of the same loan.
            if (carriesFootprint)
            {
                // B189: the coverage buffer's own pixels, which are fewer than
                // the document's when the footprint follows the compose scale.
                // Sized off THIS rectangle rather than the document one, or the
                // backup would be four times the size it needs and the copy
                // would give back what the smaller buffer just saved.
                var coverTail = _live.ToCoverage(tail);
                if (_live.CoverageTailBackup is null
                    || _live.CoverageTailBackup.Width < coverTail.Width
                    || _live.CoverageTailBackup.Height < coverTail.Height)
                {
                    _live.CoverageTailBackup?.Dispose();
                    _live.CoverageTailBackup = new SKBitmap(new SKImageInfo(
                        Math.Max(coverTail.Width, 64), Math.Max(coverTail.Height, 64),
                        SKColorType.Rgba8888, SKAlphaType.Premul));
                }

                using (var region = new SKBitmap())
                {
                    if (_live.Coverage!.ExtractSubset(region, coverTail))
                    {
                        using var px = region.PeekPixels();
                        using var view = px is null ? null : SKImage.FromPixels(px);
                        if (view is not null)
                        {
                            using var into = new SKCanvas(_live.CoverageTailBackup);
                            using var src = new SKPaint { BlendMode = SKBlendMode.Src };
                            into.DrawImage(view, 0, 0, src);
                            into.Flush();
                        }
                    }
                }

                // The tail's own second walk, which nothing timed until now: it
                // sits after StampTailMs closes, so it was invisible to the
                // split that named the tail copies.
                var tailFootprintAt = System.Diagnostics.Stopwatch.GetTimestamp();
                BrushEngine.AccumulateFootprint(
                    _live.CoverageCanvas!, live, dabs, _live.StableDabs, dabs.Count,
                    _live.CoverageScale, paperOrigin: PaperCorner);
                _live.CoverageCanvas!.Flush();
                StampFootprintMs.Add(Ms(tailFootprintAt));
            }
        }
    }

    /// <summary>
    /// Bring the live mark up to the last dab before something reads it: the
    /// tail, then the finish over everything touched since the last look.
    /// </summary>
    private void PrepareLiveMark()
    {
        StampLiveTail();
        FinishLiveMark();
    }

    /// <summary>How many times the live mark's finish ran this session, against the pointer events that asked for it.</summary>
    internal int LiveFinishes { get; private set; }

    /// <summary>
    /// Finish whatever part of the live mark the pen has touched since it was
    /// last looked at: copy that band from the raw dabs and lay the ceiling,
    /// the rim, the grain and the paper over it
    /// (<see cref="BrushEngine.FinishBand"/>). Called by everything that reads
    /// the finished mark - the frame being composed, the pen lifting - and by
    /// nothing else, so the work is done once per look and not once per
    /// pointer event.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Why it is lazy.</b> The perf lab had Watercolor at 12 ms and Oil at
    /// 25 ms a pointer event at 300 px, against an interval of 8, and the
    /// screen a second and a half behind the pen. The finish was most of
    /// Watercolor's event, and every event paid it in full although one
    /// frame shows the result of several. Deferred, consecutive bands - a
    /// 300 px dab moved 25 px - are almost the same pixels, so their union
    /// costs little more than one; and when the app is behind, the events
    /// that queue up share a finish instead of each making the queue longer.
    /// </para>
    /// <para>
    /// <b>Nothing about the pixels changes.</b> The band is copied afresh from
    /// the raw dabs each time (capping is not idempotent across a growing
    /// footprint), so finishing the union once is what finishing each band in
    /// turn came to. What a frame shows is finished to the last dab stamped;
    /// what pen-up keeps is finished to the last dab of the stroke.
    /// </para>
    /// </remarks>
    private void FinishLiveMark()
    {
        if (_live.FinishPending is not { } band) return;
        _live.FinishPending = null;
        if (_strokeBuilder.Current is not { } live
            || _live.Scratch is not { } inkSource
            || _live.Dabs is not { } dabs)
        {
            return;
        }

        var carriesFootprint = BrushEngine.NeedsFootprintCap(live.Brush)
            && _live.CoverageCanvas is not null
            && _live.Coverage is not null;
        band = SKRectI.Intersect(band, new SKRectI(0, 0, inkSource.Width, inkSource.Height));
        if (band.Width <= 0 || band.Height <= 0) return;

        _live.EnsurePostScratch(Scene.Width, Scene.Height);
        if (_live.PostScratch is not { } capped || (carriesFootprint && _live.Coverage is null)) return;

        // Re-copied from the UNCAPPED scratch rather than capped again in
        // place: capping is not idempotent across a growing footprint, so a
        // second pass over already-capped pixels would hold the mark down to
        // the ceiling it had last time.
        _live.ScratchCanvas?.Flush();
        _live.CoverageCanvas?.Flush();
        using (var into = new SKCanvas(capped))
        using (var src = new SKPaint { BlendMode = SKBlendMode.Src })
        using (var region = new SKBitmap())
        {
            if (inkSource.ExtractSubset(region, band))
            {
                using var px = region.PeekPixels();
                using var view = px is null ? null : SKImage.FromPixels(px);
                if (view is not null) into.DrawImage(view, band.Left, band.Top, src);
            }

            into.Flush();
        }

        // B349: with the brush's reach, the ceiling over this band is the swept
        // mark's - flat between passes - and it reads the support beyond the
        // band straight off the whole-stroke coverage buffer, which is why no
        // bigger band is needed. And with it everything else that finishes the
        // mark - the wet edge's rim, the grain, the paper - by the one call a
        // replay makes (docs/DESIGN-paint-path.md, phase 2).
        BrushEngine.FinishBand(
            capped, carriesFootprint ? _live.Coverage : null, band, live.Brush, _live.CoverageScale, origin: PaperCorner);
        LiveFinishes++;
        _live.PostUsed = _live.PostUsed is { } prior
            ? LivePaintSession.UnionRect(prior, band)
            : band;
        // Invariant 6, on the counters the worker pass reported to: how much
        // of the mark one finish read.
        if (_live.PostUsed is { } finished)
        {
            var finishPixels = (long)band.Width * band.Height;
            var finishedPixels = (long)finished.Width * finished.Height;
            if (finishPixels > LivePostWorstPixels) LivePostWorstPixels = finishPixels;
            if (finishedPixels > LivePostWorstMarkPixels) LivePostWorstMarkPixels = finishedPixels;
        }
        // Above zero is what makes the compositor read PostScratch instead of
        // the raw dabs (ScenePassBuilder). Points here, the same unit the
        // worker path records (B329); and the dab count in its own field.
        _live.PostStampedPoints = live.Points.Count;
        _live.PostStampedDabs = dabs.Count;
    }

    /// <summary>The points the live stroke holds right now. Tests only.</summary>
    internal int LivePointCountForTest => _strokeBuilder.Current?.Points.Count ?? 0;

    /// <summary>
    /// Where the last live pass stood, in both its units (B329). Tests only:
    /// the pair is what lets a test say each field carries the unit its name
    /// claims, on both the cap-only and the worker path.
    /// </summary>
    internal (int Points, int Dabs) LivePostStampedForTest =>
        (_live.PostStampedPoints, _live.PostStampedDabs);

    /// <summary>
    /// How far the settled prefix has reached, for the same check
    /// (B322 attempt 6).
    /// </summary>
    /// <remarks>
    /// The exact conservation law is <c>sum(settled) == StableDabs</c>, and the
    /// remainder up to the dab count is the tail still on loan. Asserting
    /// against the dab count alone is wrong and was written that way first: the
    /// final tail never settles until the stroke commits, so a correct counter
    /// looked like it was losing ten dabs.
    /// </remarks>
    internal int LiveStableDabsForTest => _live.StableDabs;

    /// <summary>
    /// The priority the live post-process is queued at (B313).
    /// </summary>
    /// <remarks>
    /// Named rather than written inline so a test can assert it. Nothing
    /// headless can prove a priority is right — that is a fact about a real
    /// dispatcher under real input — but a test can refuse the one value that
    /// is known to be wrong, which is what stops this being quietly returned to
    /// Background by someone reading the comment it used to carry.
    /// </remarks>
    internal static readonly Avalonia.Threading.DispatcherPriority LivePostPriority
        = Avalonia.Threading.DispatcherPriority.Input;

    /// <summary>
    /// Effects that cannot be applied per segment because they read the whole
    /// stroke. Texture and granulation are pointwise and could be incremental,
    /// but they are cheap enough to come along for the ride.
    /// </summary>
    /// <summary>
    /// Whether the footprint ceiling is the <em>only</em> reason this brush
    /// needs a live post-process (B293).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Soft round and Airbrush are this, and between them they are most of
    /// what an artist reaches for that is not Ink.</b> No granulation, no wet
    /// edge, no texture, no medium - so the whole worker round-trip, three
    /// rect-sized copies and an image back, exists to run a capping that costs
    /// under three milliseconds. Pencil is not this: it carries granulation at
    /// 0.15 and keeps the pass.
    /// </para>
    /// <para>
    /// Written as "needs the pass, and everything else about the pass is
    /// absent" rather than as its own list of conditions, so a term added to
    /// <see cref="NeedsLivePostProcess"/> later cannot quietly leave a brush on
    /// the shortcut that has stopped qualifying for it.
    /// </para>
    /// </remarks>
    private static bool CapIsTheWholePass(BrushSettings brush) =>
        // Every finish but a medium's, since the paint path's phase 2: the
        // ceiling and its rim, the grain and the paper are all applied in
        // place on the band the event changed (BrushEngine.FinishBand). The
        // name is from when the ceiling was the only one that was.
        BrushEngine.NeedsBandFinish(brush);

    /// <summary>
    /// Record that this region of the dab scratch has moved, so the next live
    /// post-process knows what it has to redo (B313).
    /// </summary>
    /// <summary>
    /// Put a region back after a pass took it and then did not land (B313).
    /// </summary>
    /// <remarks>
    /// A pass clears the pending region when it copies its inputs, on the
    /// assumption it is about to process them. Every way that assumption can
    /// fail — a runner that will not schedule, an exception inside the effects,
    /// a canvas resized while the worker ran — has to hand the region back, or
    /// the preview keeps a patch that no later pass has any reason to revisit.
    /// </remarks>
    private void NotePostProcessLost(SKRectI? region)
    {
        if (region is { } lost) NotePostProcessDirty(lost);
    }

    /// <summary>
    /// How often the pen actually delivers, so a slow publish cycle can be told
    /// from a pen that is not asking for one.
    /// </summary>
    /// <remarks>
    /// <b>Context for the cycle, and the thing that stops a wrong conclusion.</b>
    /// "Nine and a half publishes a second against a cycle that should allow
    /// sixteen" only means something if events are arriving fast enough to want
    /// sixteen. If the tablet delivers every 60 ms there is nothing to fix in
    /// the pipeline and the arithmetic was measuring the hand. Measured on
    /// arrival, before any filtering, so it is the pen's cadence and not this
    /// application's opinion of it.
    /// </remarks>
    internal Services.Tally EventIntervalTally => _eventIntervalTally;

    private readonly Services.Tally _eventIntervalTally = new();
    private long _lastEventAt;

    /// <summary>
    /// Pointer events the app has received, for telling an input-side gap from
    /// an app-side one (B332).
    /// </summary>
    /// <remarks>
    /// <b>The pen-interval tally cannot answer this and says so.</b> It excludes
    /// gaps over 250 ms as "the artist pausing", which is right for a cadence
    /// and wrong for a stall — a 500 ms silence at the start of a stroke is
    /// exactly what it throws away, and that is the gap the owner feels.
    /// </remarks>
    internal long PointerEventsReceived { get; private set; }

    private void NoteEventArrival()
    {
        PointerEventsReceived++;
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        if (_lastEventAt != 0)
        {
            var gap = (now - _lastEventAt) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            // A gap this long is the artist pausing, lifting or thinking, not a
            // delivery interval — counting it would report the pen as slower
            // than it is and hide the cadence the pipeline has to keep up with.
            if (gap < 250) _eventIntervalTally.Add(gap);
        }
        _lastEventAt = now;
    }

    private void NotePostProcessDirty(SKRectI region) =>
        _live.PostPending = _live.PostPending is { } prior
            ? LivePaintSession.UnionRect(prior, region)
            : region;

    private static bool NeedsLivePostProcess(BrushSettings brush) =>
        brush.Medium.Kind != MediumKind.None
        || brush.WetEdge > 0
        || brush.TextureSurface is not null
        || brush.Granulation > 0
        // A soft brush's footprint ceiling belongs here for the same reason the
        // others do: it is a property of the whole mark, not of a segment. The
        // dabs the fast path lays down are the ceiling's *input*, so capping
        // them incrementally would feed a clamped value back into the next
        // event's accumulation. Q157, and B294 is the fast-path version.
        || BrushEngine.NeedsFootprintCap(brush);

    public void BeginStroke(double x, double y, double pressure) =>
        BeginStroke(x, y, pressure, eraseWithCurrentBrush: false);


    internal (double X, double Y)? LastStrokeEndForTests => _lastStrokeEnd;

    /// <summary>
    /// How much of the live mark is settled, and how much is still on loan
    /// (B299). The pair is the incrementality of the live path made countable:
    /// the difference between them is the only work a pointer event repeats.
    /// </summary>
    internal (int Settled, int Total) LiveDabCutForTests => (_live.StableDabs, _live.DabCount);

    /// <summary>
    /// The effect brushes' working surface, for B337: whether publishing a
    /// frame leaves it as it found it. A read-only seam — the same shape as the
    /// dab counters above, and for the same reason, which is that the question
    /// cannot be asked from outside without one.
    /// </summary>
    internal SKBitmap? LiveCompositeForTests => _live.Composite;

    /// <param name="eraseWithCurrentBrush">
    /// Alt was held. The stroke erases but keeps the brush's own size, shape
    /// and dynamics — unlike switching to the eraser, which brings its own.
    /// </param>
    public void BeginStroke(double x, double y, double pressure, bool eraseWithCurrentBrush) =>
        BeginStroke(x, y, pressure, eraseWithCurrentBrush, joinFromLast: false);

    /// <summary>
    /// The brush a held alternate key paints with, and the tool it paints as,
    /// or null when the key means what it always did (Q255).
    /// </summary>
    private (BrushSettings Settings, ToolKind Tool)? AlternateBrush(BrushAlternate alternate, bool forAStroke = false)
    {
        if (alternate == BrushAlternate.None || IsEraser) return null;
        if (AlternateIdOf(SelectedBrushPreset, alternate) is not { } id
            || BrushPresetChoices.FirstOrDefault(p => p.Id == id) is not { } other)
        {
            return null;
        }
        // The other brush, at the size in hand: it reworks what this brush laid.
        // Put on the way picking it would put it on - anti-aliasing and the
        // sample source are preferences stamped per stroke, never a preset's
        // (invariant 4), and a tip it carries has to be in the document before
        // a stroke names it, or the stroke replays without it (invariant 1).
        var settings = other.Settings.Clone();
        settings.Size = CurrentToolSettings.Size;
        settings.AntiAlias = AntiAliasing;
        settings.SampleSource = SmudgeSampleSource;
        // Only when a stroke is about to be made: asking what a key would do must not edit the document.
        if (forAStroke) EnsurePresetTip(other);
        return (settings, other.Tool);
    }

    /// <summary>
    /// Whether holding the key at pen-down starts a stroke at all. Alt always
    /// does - it erases with the brush in hand when the brush names nothing.
    /// Ctrl+Alt does only for a brush with a second alternate; otherwise Ctrl
    /// is the eyedropper, as it is without Alt.
    /// </summary>
    public bool HasBrushAlternate(BrushAlternate alternate) => alternate switch
    {
        BrushAlternate.None => true,
        BrushAlternate.First => true,
        _ => AlternateBrush(alternate) is not null,
    };

    /// <summary>
    /// The brush a preset names for a key: its own choice, or the shipped
    /// brush's when it shadows one and says nothing. Empty means "none".
    /// </summary>
    internal static string? AlternateIdOf(BrushPreset? preset, BrushAlternate alternate)
    {
        if (preset is null || alternate == BrushAlternate.None) return null;
        var own = alternate == BrushAlternate.First ? preset.Alternate : preset.SecondAlternate;
        if (own is not null) return own.Length == 0 ? null : own;
        return BuiltInPresets.ShippedAlternate(preset.Id, alternate);
    }

    /// <summary>
    /// What the canvas needs to know at a press with an alternate key held:
    /// whether a stroke starts, and whether it erases.
    /// </summary>
    public (bool Starts, bool Erases) BrushAlternateAtPress(BrushAlternate alternate)
    {
        if (alternate == BrushAlternate.None) return (true, IsEraser);
        if (AlternateBrush(alternate) is { } other) return (true, other.Tool == ToolKind.Eraser);
        // No alternate named: Alt erases with the brush in hand, Ctrl+Alt is not a stroke.
        return (alternate == BrushAlternate.First, alternate == BrushAlternate.First);
    }

    /// <summary>What a held alternate key will do with the brush in hand, for the cursor and the status line.</summary>
    public string DescribeBrushAlternate(BrushAlternate alternate)
    {
        if (alternate == BrushAlternate.None) return string.Empty;
        var id = IsEraser ? null : AlternateIdOf(SelectedBrushPreset, alternate);
        if (id is not null && BrushPresetChoices.FirstOrDefault(p => p.Id == id) is { } other) return other.Name;
        return alternate == BrushAlternate.First ? "Erase with this brush" : string.Empty;
    }

    /// <param name="alternate">Which alternate key was held at the press, if any.</param>
    public void BeginStroke(double x, double y, double pressure, BrushAlternate alternate, bool joinFromLast)
    {
        _strokeAlternate = AlternateBrush(alternate, forAStroke: true);
        if (alternate == BrushAlternate.Second && _strokeAlternate is null) return;
        try
        {
            BeginStroke(x, y, pressure, eraseWithCurrentBrush: alternate == BrushAlternate.First && _strokeAlternate is null, joinFromLast);
        }
        finally
        {
            _strokeAlternate = null;
        }
    }

    /// <summary>The alternate brush the stroke being begun paints with; set only for the length of <see cref="BeginStroke(double, double, double, BrushAlternate, bool)"/>.</summary>
    private (BrushSettings Settings, ToolKind Tool)? _strokeAlternate;

    /// <summary>Add presets to the picker, for tests that need brushes that name each other.</summary>
    internal void AddPresetsForTest(params BrushPreset[] presets)
    {
        foreach (var preset in presets) BrushPresetChoices.Add(preset);
    }

    /// <param name="joinFromLast">
    /// Shift was held at the press. The stroke starts at the previous one's
    /// end and runs straight to here, which is how Photoshop draws a long
    /// straight without a ruler — and, chained, how a polyline gets drawn.
    /// </param>
    /// <summary>
    /// The symmetry the next stroke will be painted under, or null for none.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Authoring state, not the record.</b> The axis an artist is working
    /// with lives here the way a guide does; what a finished mark was painted
    /// under lives on the <see cref="Stroke"/> itself, cloned at
    /// <see cref="BeginStroke"/>. Q15 settled that split and invariant 4 wants
    /// it independently — turning the axis afterwards must not reach art
    /// already made.
    /// </para>
    /// <para>
    /// Where this belongs <em>permanently</em> is the document, beside rulers
    /// and guides, so reopening a scene finds the axis where it was left. It is
    /// view-model state for now because the gesture and the gizmo that place it
    /// are the next branch, and a key that nothing can author yet would be a
    /// key written for no reason.
    /// </para>
    /// </remarks>
    [ObservableProperty]
    private SymmetryAxis? _activeSymmetry;

    public void BeginStroke(
        double x, double y, double pressure, bool eraseWithCurrentBrush, bool joinFromLast)
    {
        // A mode that has taken the canvas takes it from every tool, not from
        // the ones the canvas control happens to route through itself. Half a
        // mark made while adjusting a grid is one you then have to find.
        if (SuppressesPainting) return;
        if (ActiveTool is not (ToolId.Brush or ToolId.Eraser)) return;
        if (IsPlaying) return;
        if (!CanEdit(ActiveLayer, "draw on it")) return;
        // A blur or smudge reworks the pixels it sits on by replacing the
        // whole layer pass live — and during a mask edit the "layer" on
        // screen is content carved by coverage, which is not the surface the
        // effect would be redoing. Refused out loud rather than misdrawn.
        // The settings this stroke is made with: the brush in hand, or the one
        // it names for the key that was held (Q255). Everything below asks
        // this, never the tool, so an alternate is set up as the brush it is.
        var strokeSettings = _strokeAlternate?.Settings ?? CurrentToolSettings;
        var tool = _strokeAlternate?.Tool ?? (IsEraser || eraseWithCurrentBrush ? ToolKind.Eraser : ToolKind.Brush);
        // An eraser erases whatever brush it borrows: the commit takes an eraser
        // stroke past the blur and smudge paths (StampStroke), so the live path
        // does too, or the pen shows a blur and lifts to an erase (B475 review).
        var reworks = (strokeSettings.Kind is BrushKind.Blur or BrushKind.Smudge) && tool != ToolKind.Eraser;
        if (EditingLayerMask && reworks)
        {
            AiStatus = "Blur and smudge don't work on a layer mask — paint or erase its coverage instead.";
            return;
        }
        // Drawing ends any run of palette edits, so the recolour lands on the
        // undo stack before the stroke does rather than after it — and before
        // the key, so a gesture that records nothing can still hand the key
        // back (DiscardStep only takes the newest step).
        CommitSwatchEdit();
        // Q197: a blur or smudge reworks the pixels already there, and an
        // alpha-locked layer paints only where there is paint — on a blank
        // page each would do nothing and leave the frame empty. Both act on
        // what the hold shows, so both start from a copy.
        var reworksWhatIsThere = reworks || ActiveLayer is { AlphaLocked: true };
        if (PaintTargetOrKey(editsWhatTheHoldShows: reworksWhatIsThere) is not { } target) return;
        // Q305: a layer its keys have moved takes the pen through its placement.
        if (!TakePenPlacement()) return;
        // A press in a neighbour of the tiled preview is a press on the page,
        // shifted by whole tiles — decided here, once, and applied to every
        // point after (see _wrapShift). Before guides, which live on the page.
        // A Shift+click joins from the last stroke's end, so the tile chosen
        // is the one that keeps the click nearest that end: a click just
        // across the seam is a short hop the copies draw, not a line back
        // across the whole page (sensitivity-guardian, on landing).
        (x, y) = EnterTile(x, y, joinFromLast ? OntoPage(_lastStrokeEnd) : null);
        // A stroke's guide is chosen once, from a direction it has committed
        // to. The anchor is where that direction is measured from, so it is
        // the unsnapped start — snapping the anchor first would measure the
        // heading from a point the hand never visited.
        _guideSnap.Begin(x, y);
        if (SnapToGuides && Scene.Guides is { Count: > 0 })
        {
            (x, y) = SnappedPoint(x, y);
            _guideSnap.Anchor(x, y);
        }
        // Shift+click: begin at the end of the last stroke and run straight to
        // the click. The segment is stamped now rather than on release, so the
        // mark is complete even if the artist never drags at all — which is
        // the whole gesture.
        var join = joinFromLast ? OntoPage(_lastStrokeEnd) : null;
        var startX = join?.X ?? x;
        var startY = join?.Y ?? y;

        // Whichever brush is in hand decides how the hand is steadied, and it
        // is decided here rather than when a slider moves — switching brushes
        // mid-drawing has to change the smoothing with them.
        _stabilizer.Settings = EffectiveStabilisation;
        _stabilizer.Begin(startX, startY);
        // An idle warm stops queueing and drops to one worker, which finishes
        // the render in hand: the cores are the stroke's now (phase 2b). Its
        // finished work is kept; the commit's flush decides what is still good.
        // Buffering for play ends too: the stroke changes what would play.
        CancelBuffering();
        if (!IsPlaying && _prewarm.IsBusy) _prewarm.Request([], 1);
        // A stroke draws on the still canvas: no held tiles under it.
        _holdTilesAfterStop = false;
        _strokeBuilder.Smoothing ??= points => _stabilizer.PostProcess(points);
        _strokeBuilder.SmoothingShape ??= () => _stabilizer.Shape;
        var (layerStartX, layerStartY) = OntoLayer(startX, startY);
        _strokeBuilder.Begin(
            tool,
            ColorHex,
            strokeSettings.Clone(),
            layerStartX, layerStartY, pressure,
            ActiveSwatchId,
            AlwaysRecordPenAxes);
        if (join is not null)
        {
            // Straight to the click, past the stabiliser: a segment the artist
            // asked to be straight must not be rounded off by smoothing.
            var (joinX, joinY) = OntoLayer(x, y);
            _strokeBuilder.Add(joinX, joinY, pressure);
            // It has a direction already; no guide may re-aim it.
            _guideSnap.HoldDirection(startX, startY);
        }
        // Live preview clips to the selection too (the registry already knows
        // the region; the document copy is added at commit).
        if (PrepareClipForSelection(_penPlacement) is { } liveClip) _strokeBuilder.Current!.ClipId = liveClip.Id;
        // A clone, so turning the axis afterwards never reaches this mark — and
        // only when it would do something, so an ordinary stroke grows no key.
        if (ActiveSymmetry is { IsIdentity: false } axis) _strokeBuilder.Current!.Symmetry = OntoLayer(axis.Clone());
        // The page as it is NOW, recorded on the stroke (Q192): a canvas
        // resized later still renders this mark about the tile it wrapped.
        if (WrapForNextStroke(strokeSettings) is { } tile) _strokeBuilder.Current!.Wrap = tile;
        // Stamped onto the stroke, not read from the layer at render time, so
        // unlocking the layer later cannot repaint what is already down.
        // The layer's alpha lock guards its content, not its mask — coverage
        // is exactly the thing a mask stroke exists to create.
        _strokeBuilder.Current!.AlphaLocked = !EditingLayerMask && ActiveLayer.AlphaLocked;

        _live.Composite?.Dispose();
        _live.Composite = null;
        _live.EffectBase?.Dispose();
        _live.EffectBase = null;
        _live.MixBeneath?.Dispose();
        _live.MixBeneath = null;
        if (reworks)
        {
            // Blur and smudge read the pixels they sit on, so they need a real
            // copy of the layer to work into. Without this a smudge preview
            // stamps plain dabs of the foreground colour for the whole drag
            // and only snaps to the real smear on pen-up.
            //
            // Two copies, not one, and the second is the fix for B33. The
            // composite is written into; the base is never written and is what
            // every dab reads. The exact render gives all of a stroke's dabs
            // the same pre-stroke pixels, so a preview that sampled the
            // composite would re-apply the effect once per pointer event — a
            // blur of a blur of a blur, forty deep by the end of a drag.
            _live.EffectBase = _cache.Get(target, Scene.Width, Scene.Height).Copy();
            _live.Composite = _live.EffectBase.Copy();
        }
        else
        {
            _live.EnsureScratch(Scene.Width, Scene.Height);
            _live.ClearScratch();
            // The ground a mixing brush reads under its dabs, taken once: the
            // committed frame is fixed until pen-up, and the cache may evict
            // its own bitmap between events (Q232; the smudge's base above).
            if (strokeSettings.Mixing is not null)
            {
                _live.MixBeneath = _cache.Get(target, Scene.Width, Scene.Height).Copy();
            }
            // B299: a hard round brush accumulates its coverage across the whole
            // stroke, so the buffer that holds it starts empty here rather than
            // being rebuilt per event. Only for the brushes that use it - every
            // other brush pays nothing for this line.
            // Both routes accumulate a running maximum and the two are mutually
            // exclusive by construction - NeedsFootprintCap requires
            // !DrawsAsOneSilhouette - so one buffer with one lifetime serves
            // them, and only the shader that fills it differs (B293).
            if (BrushEngine.DrawsAsOneSilhouette(strokeSettings)
                || BrushEngine.NeedsFootprintCap(strokeSettings))
            {
                // B189: the footprint route's coverage is a ceiling nobody
                // looks at, so it may follow the compose scale; the silhouette
                // route's coverage IS the mark and may not. Fixed for the
                // stroke — the ceiling and its rollbacks have to agree about
                // where a pixel is, and a zoom mid-stroke would move it.
                // A tooth ceiling is a few pixels of grain and stays at document
                // scale; the soft brush's ceiling may follow the compose scale.
                // The brush's own scale, never the view's. A ceiling kept at the
                // compose scale (B189) was not the ceiling the record replays
                // with, so the mark changed when the pen lifted; kept at the
                // document's it cost a 300 px soft brush twice the event. The
                // replay uses this same number (BrushEngine.CeilingScale), so
                // the live mark is the replay and can be promoted. A
                // silhouette's coverage is the mark itself and stays at 1.
                _live.BeginCoverage(
                    Scene.Width, Scene.Height,
                    BrushEngine.DrawsAsOneSilhouette(strokeSettings)
                        ? 1.0
                        : BrushEngine.CeilingScale(strokeSettings));
                LiveFootprintScaleUsed = _live.CoverageScale;
            }
        }
        _live.ResetPostProcess();
        _live.StampedCount = 0;
        _live.DabCount = 0;
        _live.StableDabs = 0;
        _live.SettledDabChanged = false;
        _live.FinishPending = null;
        _live.TailOwed = null;
        _live.TailRegion = null;
        _live.Dabs = null;
        _live.Walk.Reset();
        _live.HorizonWalk.Reset();
        // B422: the live walks hand back dabs in the scratch's own pixels, which
        // start at the paper's corner, seeded from where they are in the record.
        // Both walks, because the settle rule compares one with the other.
        _live.Walk.Origin = PaperCorner;
        _live.HorizonWalk.Origin = PaperCorner;
        _live.HorizonAgreed = 0;
        _live.WalkWork = 0;
        _live.EffectDabs = null;
        _live.EffectSettled = 0;
        _live.WetSpread = null;
        _live.Wet = null;
        _live.SmudgeCarry = default;
        _live.SmudgeRegion = null;
        _live.MixCarry = default;
        _live.MixDeposits?.Clear();
        NoteStrokeBegan();
        FlushLivePreview();
        PublishSnapshot();
    }

    // ---- the shape tool ------------------------------------------------------------

    /// <summary>Which shape the shape tool draws.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPolygonShape))]
    [NotifyPropertyChangedFor(nameof(ShapeGlyph))]
    private ShapeKind _activeShape = ShapeKind.Rectangle;

    /// <summary>Corners, when the shape is a polygon.</summary>
    [ObservableProperty]
    private int _polygonSides = 5;

    public bool IsPolygonShape => ActiveShape == ShapeKind.Polygon;

    /// <summary>The tool button's icon, so it says which shape is loaded.</summary>
    /// <remarks>
    /// A geometry from <see cref="Rendering.IconSet"/> rather than the box-drawing
    /// characters this used to return. Those were the system font's idea of a
    /// rectangle sitting next to eight hand-drawn monoline glyphs, at whatever
    /// weight and baseline that font happened to have.
    /// </remarks>
    public Avalonia.Media.Geometry? ShapeGlyph =>
        Rendering.IconSet.Resolve(Rendering.IconSet.ForShape(ActiveShape));

    /// <summary>Pick a shape, and make the shape tool active while you are at it.</summary>
    /// <remarks>
    /// Same bargain as the select variants: choosing one from the hold-list is
    /// a statement that you want to draw it, and making you click the tool
    /// again afterwards is a step with no decision in it.
    /// </remarks>
    [RelayCommand]
    private void SelectShape(ShapeKind kind)
    {
        ActiveShape = kind;
        ActiveTool = ToolId.Shape;
    }

    public IReadOnlyList<ShapeKind> ShapeChoices { get; } =
        [ShapeKind.Line, ShapeKind.Rectangle, ShapeKind.Ellipse, ShapeKind.Polygon];

    public bool IsShapeTool => ActiveTool == ToolId.Shape;


    private (double X, double Y) _shapeStart;

    /// <summary>
    /// Start a shape.
    /// </summary>
    /// <remarks>
    /// The corners are snapped like any other point, so a rectangle dropped on
    /// a grid lands on the grid — which is most of why anybody turns a grid on.
    /// </remarks>
    public void BeginShape(double x, double y)
    {
        if (RefusedOnMovedLayer("The shape tool")) return;
        if (ActiveTool != ToolId.Shape || IsPlaying) return;
        if (!CanEdit(ActiveLayer, "draw on it")) return;
        CommitSwatchEdit(); // below the key, so a click with no drag can hand it back
        if (PaintTargetOrKey() is null) return;

        (x, y) = SnappedPoint(x, y);
        _shapeStart = (x, y);
        _liveShape = new Stroke
        {
            Tool = IsEraser ? ToolKind.Eraser : ToolKind.Brush,
            Color = ColorHex,
            SwatchId = ActiveSwatchId,
            PaletteId = ActivePaletteId,
            Brush = CurrentToolSettings.Clone(),
            Points = ShapeBuilder.Outline(ActiveShape, x, y, x, y, sides: PolygonSides),
            AlphaLocked = ActiveLayer.AlphaLocked,
            Label = ActiveShape.ToString().ToLowerInvariant(),
        };
        if (PrepareClipForSelection() is { } clip) _liveShape.ClipId = clip.Id;

        _live.EnsureScratch(Scene.Width, Scene.Height);
        RenderShapePreview();
        PublishSnapshot();
    }

    /// <param name="fromCentre">Alt: grow from the first corner rather than to it.</param>
    /// <param name="regular">Shift: a square, a circle, a regular polygon.</param>
    public void MoveShape(double x, double y, bool fromCentre = false, bool regular = false)
    {
        if (_liveShape is not { } stroke) return;
        (x, y) = SnappedPoint(x, y);
        stroke.Points = ShapeBuilder.Outline(
            ActiveShape, _shapeStart.X, _shapeStart.Y, x, y, fromCentre, regular, PolygonSides);
        RenderShapePreview();
        RequestSnapshot();
    }

    public void EndShape(double x, double y, bool fromCentre = false, bool regular = false)
    {
        if (_liveShape is not { } stroke) return;
        (x, y) = SnappedPoint(x, y);
        stroke.Points = ShapeBuilder.Outline(
            ActiveShape, _shapeStart.X, _shapeStart.Y, x, y, fromCentre, regular, PolygonSides);
        CancelShape();

        if (PaintTarget() is not { } target) return;
        // A click with no drag is not a shape. Committing it would leave a
        // single dab where the artist expected a rectangle.
        var dx = x - _shapeStart.X;
        var dy = y - _shapeStart.Y;
        if (dx * dx + dy * dy < 1.0)
        {
            TakeBackUnusedKey(); // the press may have keyed a hold for nothing
            AiStatus = "Drag to size the shape.";
            return;
        }

        var clip = PrepareClipForSelection();
        if (clip is not null) stroke.ClipId = clip.Value.Id;
        using (PerfLog.Begin("commit.freeze")) FreezeSampledBackdrop(stroke);
        RememberDocumentBrush();
        // B382: a shape drawn on a posed layer is carried back to rest like a
        // brush stroke, so it stays where it was dragged out.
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
    }

    public void CancelShape()
    {
        if (_liveShape is null) return;
        _liveShape = null;
        _live.ClearScratch();
        _publish.InvalidateWholeCanvas();
        PublishSnapshot();
    }

    private void RenderShapePreview()
    {
        if (_liveShape is not { } stroke || _live.ScratchCanvas is null) return;
        _live.ClearScratch();
        var info = new SKImageInfo(Scene.Width, Scene.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
        // The same stroke the commit will record, at full opacity — the
        // overlay applies the brush's own, so baking it here would double it.
        var preview = new Stroke
        {
            Tool = ToolKind.Brush,
            Color = stroke.Color,
            SwatchId = stroke.SwatchId,
            PaletteId = stroke.PaletteId,
            ClipId = stroke.ClipId,
            Brush = stroke.Brush.Clone(),
            Points = [.. stroke.Points],
        };
        preview.Brush.Opacity = 1;
        // With the layer beneath, so a mixing brush's shape previews what its
        // commit will pick up (the adversary); every other brush ignores it.
        var beneath = preview.Brush.Mixing is not null && PaintTarget() is { } shapeFrame
            ? _cache.Get(shapeFrame, Scene.Width, Scene.Height)
            : null;
        BrushEngine.StampStroke(_live.ScratchCanvas, preview, info, beneath, origin: PaperCorner);
        _live.ScratchCanvas.Flush();
        _live.ScratchUsed = new SKRectI(0, 0, Scene.Width, Scene.Height);
        _publish.InvalidateWholeCanvas();
    }

    /// <summary>Abandon the gradient being dragged, recording nothing.</summary>
    public void CancelGradient()
    {
        if (_liveGradient is null) return;
        ClearLiveGradient();
        TakeBackUnusedKey(); // the press may have keyed a hold for nothing
    }

    private void ClearLiveGradient()
    {
        if (_liveGradient is null) return;
        _liveGradient = null;
        _live.ClearScratch();
        GradientAxisChanged?.Invoke(null, null);
        _publish.InvalidateWholeCanvas();
        PublishSnapshot();
    }

    /// <summary>
    /// Re-render the whole preview rather than an increment. A gradient is
    /// full-canvas by nature — one shader-filled rect, which Skia does in a
    /// single native pass — and every pointer move redefines the axis, so
    /// there is nothing from the previous frame worth keeping.
    /// </summary>
    private void RenderGradientPreview()
    {
        if (_liveGradient is not { } stroke || _live.ScratchCanvas is null) return;
        _live.ClearScratch();
        var info = new SKImageInfo(Scene.Width, Scene.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
        // Opacity and the alpha lock stay on the overlay so they are not baked
        // in twice; the scratch holds the unmodulated ramp.
        var preview = new Stroke
        {
            Tool = ToolKind.Gradient,
            GradientId = stroke.GradientId,
            Color = stroke.Color,
            ClipId = stroke.ClipId,
            Brush = new BrushSettings { Opacity = 1, AntiAlias = stroke.Brush.AntiAlias },
            Points = [.. stroke.Points],
        };
        BrushEngine.StampStroke(_live.ScratchCanvas, preview, info, origin: PaperCorner);
        _live.ScratchCanvas.Flush();
        _live.ScratchUsed = new SKRectI(0, 0, Scene.Width, Scene.Height);
        GradientAxisChanged?.Invoke(
            (stroke.Points[0].X, stroke.Points[0].Y), (stroke.Points[1].X, stroke.Points[1].Y));
        _publish.InvalidateWholeCanvas();
    }

    /// <summary>All coalesced samples of one pointer event → one stamp + one (coalesced) repaint.</summary>
    public void MoveStrokeBatch(IReadOnlyList<PointerSample> samples)
    {
        if (!_strokeBuilder.IsActive) return;
        // What one pointer batch costs the UI thread, for the lab's paint
        // scenario: the stamp, the preview flush and the publish request. Off,
        // this is one static read (Q209).
        using var perf = PerfLog.Begin("stroke.move");
        // B189: clocked on arrival so the render report can price the whole
        // pen→screen chain on the artist's machine, not just the stamp.
        var arrived = Rendering.StrokeToScreen.EventArrived();
        NoteEventArrival();
        foreach (var s in samples)
        {
            // Onto the page FIRST: the stabiliser was started on the shifted
            // start point and the guides live on the page, so both must see
            // the sample in the same frame — fed the raw pointer, an EMA
            // filter would pull the mark a whole tile towards the hand
            // (adversary, on landing).
            var (sx, sy) = ShiftIntoTile(s.X, s.Y);
            var (fx, fy) = _stabilizer.FilterLive(sx, sy);
            var (x, y) = OntoLayer(Guided(fx, fy));
            _strokeBuilder.Add(x, y, s.Pressure, s.TiltX, s.TiltY, s.Speed);
        }
        if (_stabilizer.BrushPosition is { } anchor) LazyBrushMoved?.Invoke(anchor.X, anchor.Y);
        FlushLivePreview();
        Rendering.StrokeToScreen.Shared.Stamped(arrived);
        RequestSnapshot();
    }

    public void MoveStroke(double x, double y, double pressure) =>
        MoveStrokeBatch([new PointerSample(x, y, pressure)]);

    /// <summary>
    /// Stamp the dabs of the live stroke that are not in the preview yet.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The whole stroke goes to the engine every time, and only the new dabs are
    /// drawn.</b> This used to hand over a two-point <c>tail</c> instead, which was the
    /// cause of B45: the dab walk carries a spacing phase, a travelled distance, a
    /// heading and a step size, and a tail restarts all four. An artist saw that as the
    /// mark changing the instant they let go — denser live than committed, paint load that
    /// only depleted on release, and a tip texture that jumped because dabs landing
    /// elsewhere are seeded elsewhere.
    /// </para>
    /// <para>
    /// The tail survives for <em>bounds</em>, which is a different question: what changed
    /// on screen since the last event is genuinely the segment, and repainting the whole
    /// stroke's region every event would break invariant 6.
    /// </para>
    /// </remarks>
    private void FlushLivePreview()
    {
        if (_strokeBuilder.Current is not { } live) return;
        var points = live.Points;
        if (_live.StampedCount >= points.Count) return;

        var from = Math.Max(0, _live.StampedCount - 1); // overlap one point so segments connect
        var tail = new Stroke
        {
            Tool = live.Tool,
            Color = live.Color,
            SwatchId = live.SwatchId,
            Brush = live.Brush,
            ClipId = live.ClipId,
            AlphaLocked = live.AlphaLocked,
            Points = points.Skip(from).ToList(),
            // Or the segment would be bounded as though the mark had no
            // reflections, and every copy but the drawn one would stay on
            // screen from the previous event.
            Symmetry = live.Symmetry,
            Wrap = live.Wrap,
        };
        var info = new SKImageInfo(Scene.Width, Scene.Height, SKColorType.Rgba8888, SKAlphaType.Premul);

        // Where this segment landed, per symmetry copy — worked out once here
        // because two consumers want it: the scratch's extent and the publish.
        //
        // The drawn mark keeps its own single call. An earlier version of this
        // asked SymmetryCopies for the lot and looped twice, which cost a stroke
        // with no symmetry a second DraftSegmentBounds every pointer event —
        // found by leak-hunter, and the one cost this feature may not add.
        // copies[0] is always the drawn mark and always null, so `segment` is
        // exactly the call that was here before symmetry existed.
        var copies = BrushEngine.SymmetryCopies(live);
        // B422: in surface pixels, like the scratch and the picture it dirties.
        var segment = BrushEngine.DraftSegmentBounds(tail, info, PaperCorner);

        // Null for the overwhelmingly common case: no array, no loop, nothing.
        SKRectI?[]? copyRegions = null;
        if (copies.Length > 1)
        {
            copyRegions = new SKRectI?[copies.Length - 1];
            for (var i = 1; i < copies.Length; i++)
            {
                copyRegions[i - 1] = BrushEngine.DraftSegmentBounds(tail, info, PaperCorner, copies[i]);
            }
        }

        if (_live.Composite is not null)
        {
            // The pristine base is for BLUR only, and the distinction is the
            // physics rather than a detail. A blur re-derives its dab from the
            // pre-stroke pixels, so every dab of a stroke must see the same
            // source or the effect compounds once per pointer event (B33). A
            // smudge *carries*: each dab has to see the deposits the previous
            // ones left, which is how a smear travels at all — the committed
            // path gives it the very bitmap it is writing, and the draft has to
            // match or the preview stops matching the commit.
            // The whole stroke's dabs, so they land where the commit will put them — a
            // per-segment walk restarts the spacing phase and Densify sees two points, which was
            // 1148 px of over-coverage on the blur (B54) and the same defect on the smudge
            // (B69/B89). Only the dabs that are not settled yet are stamped.
            //
            // Kept between events and resumed, as the paint path's are (LiveDabWalk): this was
            // a walk of the whole stroke and a comparison of every dab on every pointer event,
            // the cost that stopped a long line following the pen (B449), left standing here
            // when paint was fixed. The paths are exclusive - a stroke is an effect or paint -
            // so they share the one kept walk.
            var firstEffectWalk = _live.EffectDabs is null;
            var walk = _live.Walk.Of(live);
            var settled = firstEffectWalk
                ? (walk.Count == 0 ? 0 : 1)
                : BrushEngine.StablePositions(walk, _live.Walk.Kept, _live.Walk.Replaced);
            // B475: a blur or smudge stamps a settled dab for good, so it settles no
            // further than the paint path's horizon - a position that agreed across
            // two events can still be nudged by smoothing. Never backwards: what is
            // stamped for good stays, and the guard below watches it. Water asks the
            // horizon itself (StampLiveWet), and a walk of it must not run twice.
            if (live.Brush.Wet is null)
            {
                settled = Math.Max(_live.EffectSettled, Math.Min(settled, HorizonSettled(live, walk, firstEffectWalk)));
            }
            _live.WalkWork = _live.Walk.LastWalked + Math.Max(0, walk.Count - _live.Walk.Kept);

            // A smudge settles a dab by its place alone, and stamps it for good.
            // If such a dab later changes in anything else - its pressure, which
            // is its width - the working copy is no longer the record's, and the
            // stroke is rendered from its record at pen-up and not kept (B472;
            // the paint path's rule, SettledDabChanged). No input has been found
            // that does this - review reasoned it possible on a ruled line under
            // a wide smoothing window, and five such cases stay exact - so this
            // is a guard and costs a comparison of the rewritten tail.
            // A blur stamps its settled dabs for good the same way (B475).
            if (!firstEffectWalk && !_live.SettledDabChanged
                && (live.Brush.Kind == BrushKind.Smudge || (live.Brush.Kind == BrushKind.Blur && live.Brush.Wet is null)))
            {
                var keptDabs = _live.Walk.Kept;
                var replaced = _live.Walk.Replaced;
                var stamped = Math.Min(_live.EffectSettled, keptDabs + replaced.Count);
                if (walk.Count < _live.EffectSettled)
                {
                    _live.SettledDabChanged = true;
                    _live.WhySettledDabChanged = $"the stroke lost dabs already stamped: {walk.Count} of {_live.EffectSettled}";
                }
                for (var i = keptDabs; i < Math.Min(stamped, walk.Count) && !_live.SettledDabChanged; i++)
                {
                    if (walk[i].Equals(replaced[i - keptDabs])) continue;
                    _live.SettledDabChanged = true;
                    _live.WhySettledDabChanged = $"{live.Brush.Kind.ToString().ToLowerInvariant()} dab {i} of {walk.Count} changed after it was stamped";
                }
            }

            if (live.Brush.Kind == BrushKind.Blur && live.Brush.Wet is not null && _live.EffectBase is not null)
            {
                // A rewetting brush (Q255): its result is a function of the layer as it
                // was and of where the brush has been, so the rectangle the pen has just
                // changed is rendered on its own and is what a replay draws there.
                StampLiveWet(live, walk, firstEffectWalk);
            }
            else
            {
                StampLiveRework(live, walk, settled);
            }

            _live.EffectSettled = settled;
            _live.EffectDabs = walk;
        }
        else if (_live.ScratchCanvas is not null)
        {
            // Dabs only — no opacity, no layer copy. The compositor lays the
            // scratch over the layer and applies the stroke's opacity once,
            // so self-crossings look identical live and committed.
            //
            // The whole stroke, with the dabs already in the scratch skipped: the walk
            // has to run from the start for its phase, travel and heading to match the
            // commit, and only the drawing is incremental.
            StampLiveDabs(live, info);
            // The finish can reach past the dabs that caused it; the screen has
            // to be told about all of it.
            if (_live.FinishedBand is { } finishedBand) _publish.MarkDirty(finishedBand);
            // Every copy's extent, not just the drawn mark's. ScratchUsed is
            // what the scratch is cleared over when the stroke ends, so a copy
            // missing from it is ink left behind for the next stroke to
            // composite — and a union is the right shape here precisely because
            // this is not a per-event repaint.
            if (segment is { } used)
            {
                _live.ScratchUsed = _live.ScratchUsed is { } prior
                    ? LivePaintSession.UnionRect(prior, used)
                    : used;
            }

            if (copyRegions is not null)
            {
                foreach (var region in copyRegions)
                {
                    if (region is not { } copied) continue;
                    _live.ScratchUsed = _live.ScratchUsed is { } prior
                        ? LivePaintSession.UnionRect(prior, copied)
                        : copied;
                }
            }
        }
        // Only the segment's neighbourhood changed on screen — once per copy,
        // because a symmetric mark changed N neighbourhoods and they are not
        // adjacent.
        //
        // NOTE: PublishState.MarkDirty unions into one pending rectangle, so N
        // calls currently repaint the box enclosing the copies rather than the
        // copies. That is the union this stroke's own baseline
        // (DrawingCostBaselineTests, DrawingRegionBaselineTests) exists to
        // measure, and carrying disjoint regions through route selection, the
        // compose ring and the tiled path is its own piece of work. Calling per
        // copy is right either way: it is what the publish layer will want when
        // it can hold a region list, and until then the union is at least
        // correct rather than stale.
        var published = false;
        if (segment is { } rect)
        {
            _publish.MarkDirty(rect);
            published = true;
        }

        if (copyRegions is not null)
        {
            foreach (var region in copyRegions)
            {
                if (region is not { } copied) continue;
                _publish.MarkDirty(copied);
                published = true;
            }
        }

        if (!published) _publish.InvalidateWholeCanvas();
        _live.StampedCount = points.Count;

        // The cap-only brushes never queue a pass: StampLiveDabs has already
        // done the capping in place, band-local and on this thread (B293).
        if (_live.Composite is null
            && NeedsLivePostProcess(live.Brush)
            && !CapIsTheWholePass(live.Brush))
        {
            RequestLivePostProcess();
        }
    }

    /// <summary>
    /// Bring the smudge composite up to date: settled dabs permanently, the provisional tail on
    /// loan, and the carried colour checkpointed at the boundary between them.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>B69/B89.</b> This used to be a per-segment <c>AppendDraft</c>, which restarted the dab
    /// walk's spacing phase, the carried colour and the heading on every pointer event, and
    /// re-smeared the one-point overlap where segments join. All four differences appeared at once
    /// when the pen lifted and the whole stroke was re-rendered from the record.
    /// </para>
    /// <para>
    /// The three steps are ordered exactly as <see cref="StampLiveDabs"/>'s are, and for the same
    /// reason — dabs have to reach the surface in index order for the accumulation to match a
    /// single pass. Take back the old tail, extend the settled prefix, lend the new tail.
    /// </para>
    /// <para>
    /// <b>Why this is exact rather than merely closer.</b> After the restore the composite holds
    /// precisely "pre-stroke pixels + dabs 0..settled-1", and <see cref="_live.SmudgeCarry"/> is the
    /// colour a single pass would be carrying at that index. Replaying the rest is then the same
    /// sequence the commit runs. Reads that reach outside the restored region — a smudge samples up
    /// to <c>radius × SmudgeRadius</c> away — can only touch settled pixels, which are already
    /// final.
    /// </para>
    /// <para>
    /// <b>And why not simply replay every dab each event</b>, which is exact by construction: the
    /// blur measured that at 194 ms an event by the 300th point against 20.8 ms for the settled
    /// range, and <c>LerpDab</c> is a per-pixel loop with the same shape of cost. Invariant 6 says
    /// no.
    /// </para>
    /// </remarks>
    /// <summary>
    /// A rewetting stroke under the pen: the rectangle reached by the dabs this
    /// event added or moved - and by the ones they replaced - rendered from the
    /// layer as it was before the stroke, and written over the composite.
    /// </summary>
    /// <remarks>
    /// Bounded by what changed, not by the stroke (invariant 6): the render of
    /// a rectangle on its own is the whole render's there, to the byte
    /// (<c>WaterRewetsTests.APieceIsTheWholeToTheByte</c>), so nothing outside
    /// the rectangle has to be touched and what is on screen at pen-up is what
    /// the record replays.
    /// </remarks>
    /// <summary>
    /// How many of the stroke's dabs no later input can move: the dabs a walk of
    /// the stroke with its newest points taken away - the settle horizon and the
    /// smoothing's reach - agrees with. The paint path's rule, and the one every
    /// stroke that stamps dabs for good settles by.
    /// </summary>
    /// <remarks>
    /// B475: a blur or smudge used to settle a dab once its position agreed
    /// across two events, and smoothing can still nudge such a dab - by 3e-5 px
    /// at the end of a smoothed stroke, enough for the stamped-dab guard to send
    /// the stroke back to a full render at pen-up (0.2 to 0.9 s at 150 to 300 px).
    /// </remarks>
    private int HorizonSettled(Stroke live, IReadOnlyList<BrushEngine.Dab> dabs, bool first)
    {
        var points = live.Points;
        var keepPoints = points.Count - (BrushEngine.SettleHorizonPoints + Math.Max(0, _stabilizer.SmoothingHorizon));
        if (keepPoints <= 0) return 0;
        TrimmedInto(_live.HorizonPoints, points, keepPoints);
        var without = _live.HorizonWalk.Of(new Stroke { Tool = live.Tool, Brush = live.Brush, Points = _live.HorizonPoints });
        var known = first ? 0 : Math.Min(_live.HorizonAgreed, Math.Min(_live.Walk.Kept, _live.HorizonWalk.Kept));
        var settled = BrushEngine.SettledPrefix(dabs, without, known, out var agreed);
        _live.HorizonAgreed = agreed;
        return settled;
    }

    private void StampLiveWet(Stroke live, IReadOnlyList<BrushEngine.Dab> dabs, bool first)
    {
        if (_live.Composite is not { } composite || _live.EffectBase is not { } before) return;
        int width = composite.Width, height = composite.Height;
        if (live.ClipId is null)
        {
            // Kept between events: only the pixels the moving tip changed are
            // redone. The dabs it may treat as final are the ones the paint path
            // stamps for good - the same with the newest points taken away.
            var settled = HorizonSettled(live, dabs, first);
            // B422: the dabs are in the layer's pixels; the water's clouds and
            // paper are the document's, so the stroke is told the corner.
            if (_live.Wet is not { } wet || !wet.Fits(width, height, live.Brush, PaperCorner))
            {
                _live.Wet = wet = new WetStroke(width, height, live.Brush, PaperCorner);
            }
            var changed = wet.Update(before.GetPixelSpan(), before.RowBytes, dabs, settled, composite.GetPixelSpan(), composite.RowBytes);
            if (changed.Width > 0 && changed.Height > 0)
            {
                composite.NotifyPixelsChanged();
                _publish.MarkDirty(changed);
            }
            return;
        }

        var kept = first ? 0 : _live.Walk.Kept;
        var region = WetBleed.Bounds(dabs, kept, dabs.Count, live.Brush, width, height);
        if (!first && _live.Walk.Replaced.Count > 0)
        {
            var gone = WetBleed.Bounds(_live.Walk.Replaced, 0, _live.Walk.Replaced.Count, live.Brush, width, height);
            if (gone.Width > 0 && gone.Height > 0)
            {
                region = region.Width > 0 && region.Height > 0 ? SKRectI.Union(region, gone) : gone;
            }
        }
        if (region.Width <= 0 || region.Height <= 0) return;

        var bytes = region.Width * region.Height * 4;
        var rendered = System.Buffers.ArrayPool<byte>.Shared.Rent(bytes);
        try
        {
            var radius = WetBleed.SpreadRadius(live.Brush);
            if (_live.WetSpread is not { } spread || !spread.Fits(before.Width, before.Height, radius))
            {
                _live.WetSpread = spread = new WetBleed.Spread(before.Width, before.Height, radius);
            }
            // B422: as the commit calls it — stroke positions and the corner apart,
            // so the dabs land in the layer's pixels and the clouds and paper
            // stay the document's. `dabs` is this same walk, moved.
            WetBleed.Render(
                before.GetPixelSpan(), before.Width, before.Height, before.RowBytes, _live.Walk.InStrokeSpace, live.Brush, region,
                rendered.AsSpan(0, bytes), origin: PaperCorner, spread: spread);
            var into = composite.GetPixelSpan();
            var rowBytes = composite.RowBytes;
            if (live.ClipId is null)
            {
                for (var y = 0; y < region.Height; y++)
                {
                    rendered.AsSpan(y * region.Width * 4, region.Width * 4)
                        .CopyTo(into.Slice(((region.Top + y) * rowBytes) + (region.Left * 4), region.Width * 4));
                }
                composite.NotifyPixelsChanged();
            }
            else
            {
                // Under a selection a replay lays the result over the layer as it was,
                // through the selection's soft edge. The same here: the layer as it was
                // put back in the rectangle, and the result drawn through the same clip.
                var pre = before.GetPixelSpan();
                var preRow = before.RowBytes;
                for (var y = 0; y < region.Height; y++)
                {
                    pre.Slice(((region.Top + y) * preRow) + (region.Left * 4), region.Width * 4)
                        .CopyTo(into.Slice(((region.Top + y) * rowBytes) + (region.Left * 4), region.Width * 4));
                }
                composite.NotifyPixelsChanged();
                using var result = new SKBitmap(new SKImageInfo(region.Width, region.Height, SKColorType.Rgba8888, SKAlphaType.Premul));
                rendered.AsSpan(0, bytes).CopyTo(result.GetPixelSpan());
                result.NotifyPixelsChanged();
                using var canvas = new SKCanvas(composite);
                using var replace = new SKPaint { BlendMode = SKBlendMode.Src };
                BrushEngine.WithStrokeClip(canvas, live, () => canvas.DrawBitmap(result, region.Left, region.Top, replace));
                canvas.Flush();
            }
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(rendered);
        }
        _publish.MarkDirty(region);
    }

    /// <summary>
    /// Bring a smudge's or a blur's working copy of the layer up to date: settled
    /// dabs for good, the tail on loan over a copy taken back next event - so each
    /// dab lands once, in order, as a replay lands it.
    /// </summary>
    /// <remarks>
    /// A blur needs no carry, since every dab reads the layer as it was; what it
    /// needed was not to be taken back under the tail, which is what its draft
    /// did (B475).
    /// </remarks>
    private void StampLiveRework(Stroke live, IReadOnlyList<BrushEngine.Dab> dabs, int settled)
    {
        if (_live.Composite is not { } composite) return;
        var info = new SKImageInfo(
            composite.Width, composite.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
        var blur = live.Brush.Kind == BrushKind.Blur;
        // Every blur dab reads the layer as it was, never the copy being drawn
        // into - StampBlurRange reads it through a view, not a copy. BeginStroke
        // always makes it for a blur.
        if (blur && _live.EffectBase is null) return;
        var before = _live.EffectBase!;
        using var canvas = new SKCanvas(composite);

        // 1. Take back the tail lent out last time, so the composite is the settled prefix again.
        //    Only the part of the buffer that tail used — the backup is sized to the largest seen,
        //    so drawing all of it would scale a bigger image into a smaller rect.
        if (_live.SmudgeRegion is { } lent && _live.SmudgeBackup is not null)
        {
            // **B337: what this rewrites has to be repainted, and it is behind
            // the pen.** The caller marks only the new segment dirty, which is
            // right for a brush that lays ink forward and wrong for one that
            // takes its own tail back — those pixels change on the composite
            // and, unmarked, the compositor keeps showing the previous ones.
            // Invisible until publishes happen more than once per stroke, which
            // is why it survived from B69/B89 to here.
            _publish.MarkDirty(lent);
            using var restore = SKImage.FromBitmap(_live.SmudgeBackup);
            using var src = new SKPaint { BlendMode = SKBlendMode.Src };
            canvas.DrawImage(
                restore,
                new SKRect(0, 0, lent.Width, lent.Height),
                new SKRect(lent.Left, lent.Top, lent.Right, lent.Bottom),
                src);
            canvas.Flush();
            _live.SmudgeRegion = null;
        }

        // Everything this event will re-stamp: the dabs the settled cut is about
        // to absorb, and the tail lent out after them. Taken from the PREVIOUS
        // settled cut, which is still what _live.EffectSettled holds here — the
        // caller advances it after this returns.
        if (BrushEngine.RangeBounds(dabs, _live.EffectSettled, live.Brush, info) is { } rewritten)
        {
            _publish.MarkDirty(rewritten);
        }

        // 2. Everything whose position has stopped moving, permanently — and the carry it ends on
        //    becomes the checkpoint the next event resumes from.
        if (settled > _live.EffectSettled)
        {
            if (blur)
            {
                BrushEngine.StampBlurRange(canvas, before, live, info, dabs, _live.EffectSettled, settled);
            }
            else
            {
                _live.SmudgeCarry = BrushEngine.StampSmudgeRange(
                    canvas, composite, live, dabs, _live.EffectSettled, settled, _live.SmudgeCarry);
            }
        }

        // 3. The rest on loan, so the smear reaches the pen tip. Backed up first, because a smudge
        //    reads what it writes: re-stamping these next event without taking them back would
        //    compound the smear instead of replacing it.
        if (BrushEngine.RangeBounds(dabs, settled, live.Brush, info) is { } tail)
        {
            canvas.Flush();
            if (_live.SmudgeBackup is null
                || _live.SmudgeBackup.Width < tail.Width || _live.SmudgeBackup.Height < tail.Height)
            {
                _live.SmudgeBackup?.Dispose();
                _live.SmudgeBackup = new SKBitmap(new SKImageInfo(
                    Math.Max(tail.Width, 64), Math.Max(tail.Height, 64),
                    SKColorType.Rgba8888, SKAlphaType.Premul));
            }
            // A real copy, not a subset view: SKBitmap.ExtractSubset SHARES the source's pixels, so
            // using it as the backup would make it track the composite and the rollback a no-op.
            // The subset is taken first and only then wrapped, so no full-canvas SKImage is built.
            using (var region = new SKBitmap())
            {
                if (composite.ExtractSubset(region, tail))
                {
                    using var pixels = region.PeekPixels();
                    using var view = pixels is null ? null : SKImage.FromPixels(pixels);
                    if (view is not null)
                    {
                        using var into = new SKCanvas(_live.SmudgeBackup);
                        using var src = new SKPaint { BlendMode = SKBlendMode.Src };
                        into.DrawImage(view, 0, 0, src);
                        into.Flush();
                        _live.SmudgeRegion = tail;
                    }
                }
            }

            if (blur)
            {
                BrushEngine.StampBlurRange(canvas, before, live, info, dabs, settled, dabs.Count);
            }
            else
            {
                // The returned carry is deliberately dropped: these dabs are provisional, so the
                // checkpoint must stay at the settled boundary.
                BrushEngine.StampSmudgeRange(
                    canvas, composite, live, dabs, settled, dabs.Count, _live.SmudgeCarry, checkpoint: false);
            }
            canvas.Flush();
        }
    }

    /// <summary>
    /// Bring the scratch up to date with the stroke: settled dabs permanently, the
    /// provisional tail on loan.
    /// </summary>
    /// <remarks>
    /// The three steps are ordered the way they are because the dabs have to reach the
    /// scratch in index order for the accumulation to match a single-pass render: take
    /// back the old tail, add whatever became settled, then lend the new tail.
    /// </remarks>
    /// <summary>
    /// Stamp symmetry's copies of the dabs whose position has settled, and
    /// report the region each one changed.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Settled dabs only, and that is the whole design.</b> The tail
    /// machinery either side of this exists because provisional dabs <em>move</em>
    /// between pointer events, so their pixels have to be taken back before the
    /// next ones land. A settled dab never moves again, so a copy of one can be
    /// stamped permanently — no backup, no rollback, and no per-copy state at
    /// all. That is what keeps the hottest code in the application unchanged by
    /// symmetry rather than merely equivalent.
    /// </para>
    /// <para>
    /// <b>What it costs is one event of lag.</b> A copy trails the drawn mark by
    /// the provisional range — the few dabs still under the pen — so at 60 Hz
    /// the mirrored tip sits a few pixels behind the real one and catches up
    /// continuously. The commit renders every dab of every copy exactly, so this
    /// is a property of the preview and never of the art. An artist working with
    /// a mirror is watching the shape, not the last few pixels of the reflected
    /// tip; giving the copies their own tails would buy those pixels for a
    /// backup and a rollback per copy per event.
    /// </para>
    /// <para>
    /// <b>Called before the drawn mark lends its tail, deliberately.</b> Copy 0
    /// backs up the region under its provisional dabs and restores it next
    /// event. A copy landing inside that region — a stroke crossing its own axis
    /// — must therefore already be in the backup, or the rollback would erase
    /// it. Stamping the copies first is what makes that true.
    /// </para>
    /// </remarks>
    private void StampSettledCopies(
        Stroke live, IReadOnlyList<BrushEngine.Dab> dabs, int from, int to, SKImageInfo info,
        bool carriesFootprint)
    {
        if (_live.ScratchCanvas is null || to <= from) return;

        var copies = SurfaceSymmetryCopies(live);
        if (copies.Length <= 1) return;

        foreach (var copy in copies)
        {
            // The drawn mark is copy 0 and is stamped by the caller, on the
            // path it took before symmetry existed.
            if (copy is not { } m) continue;
            // A copy that misses the page costs a bounds pass and nothing
            // else — the same test the commit path makes. Wrap offers eight
            // neighbours for every stroke, and without this a mid-page stroke
            // paid eight full dab walks per event for copies Skia then threw
            // away (perf-warden, on landing).
            if (BrushEngine.RangeBounds(dabs, from, to, live.Brush, info, m) is null) continue;

            _live.ScratchCanvas.Save();
            _live.ScratchCanvas.Concat(m);
            // A mixing stroke's copies lay the drawn mark's colours (Q232).
            BrushEngine.StampDabRange(_live.ScratchCanvas, live, dabs, from, to, null, false, _live.MixDeposits, paperOrigin: PaperCorner);
            _live.ScratchCanvas.Restore();

            if (carriesFootprint && _live.CoverageCanvas is { } cover)
            {
                // The coverage canvas already carries the document-to-coverage
                // scale (B189), so concatenating a document-space matrix onto it
                // composes correctly: a point goes through the reflection and
                // then through the scale.
                cover.Save();
                cover.Concat(m);
                BrushEngine.StampDabRange(cover, live, dabs, from, to, cover, footprintOnly: true, paperOrigin: PaperCorner);
                cover.Restore();
            }
        }

        _live.ScratchCanvas.Flush();
        _live.CoverageCanvas?.Flush();

        // The scratch now holds ink outside the drawn mark's extent, so the
        // clear at stroke end has to know about it.
        foreach (var copy in copies)
        {
            if (BrushEngine.RangeBounds(dabs, from, to, live.Brush, info, copy) is not { } band) continue;
            _live.ScratchUsed = _live.ScratchUsed is { } prior
                ? LivePaintSession.UnionRect(prior, band)
                : band;
            NotePostProcessDirty(band);
        }
    }

    /// <summary>
    /// Make <paramref name="into"/> the first <paramref name="keep"/> of
    /// <paramref name="points"/>. A copy of every point an event, into a list
    /// the session keeps: linear in the stroke like the densify cache's own
    /// scan for what changed, and like it a few microseconds at 3000 points -
    /// kept whole because smoothing may move any of the newest points and a
    /// list that missed one would walk a stroke nobody drew.
    /// </summary>
    private static void TrimmedInto(List<StrokePoint> into, IReadOnlyList<StrokePoint> points, int keep)
    {
        into.Clear();
        for (var i = into.Count; i < keep; i++) into.Add(points[i]);
    }

    /// <summary>What the last pointer event did to find the stroke's dabs, for the test that bounds it.</summary>
    internal int LiveWalkWorkForTest => _live.WalkWork;

    /// <summary>How many dabs the effect draft (blur, smudge) has walked for the stroke in hand.</summary>
    internal int LiveEffectDabCountForTest => _live.EffectDabs?.Count ?? 0;

    private void StampLiveDabs(Stroke live, SKImageInfo info)
    {
        if (_live.ScratchCanvas is null) return;

        // One walk, then every question answered from its result.
        //
        // The walk is kept from the last event and resumed where the stroke
        // stopped changing (LiveDabWalk). It used to be the whole stroke every
        // pointer event, on a densify cache (B46) - and then twice, for the
        // settle rule below, with both lists compared from their first dab.
        // On a line drawn for ten seconds that was most of what an event cost
        // and it kept growing: the mark stopped following the pen part way and
        // appeared whole at pen-up. The dabs are the reference walk's to the
        // bit (LiveDabWalkTests); what changed is that the work is the tail's.
        var firstWalk = _live.Dabs is null;
        var walk = _live.Walk;
        var dabs = walk.Of(live);
        var work = walk.LastWalked;
        // <b>A silhouette brush is now incremental, and B299 is why it had to
        // be.</b> Its coverage is accumulated as a running maximum rather than
        // unioned as a path (B311), and max is order-independent and idempotent
        // - so a dab already accumulated never has to be looked at again. That
        // is the property a path union could not offer, and the reason three
        // attempts to give the old mechanism a settled cut failed: its outline
        // is not a prefix of itself, so no prefix of the dab list had settled
        // pixels.
        //
        // With max, `StableCount` is finally the right question. Coverage at a
        // pixel is the largest any ONE dab puts there, so a dab whose position
        // has stopped moving contributes a fixed amount for ever. There is no
        // run, no chord and no anchor to reach back past.
        //
        // What max cannot do is take a dab back: a moving tail would otherwise
        // smear its own history into the buffer. So the tail keeps exactly the
        // backup-and-replace the scratch already used, moved one level down onto
        // the coverage buffer.
        var wholeMark = BrushEngine.DrawsAsOneSilhouette(live.Brush);
        // B189: a dab that drifted a fraction of a pixel is settled, for a brush
        // with nothing seeded from its position. At size 500 an event re-stamps
        // as many dabs as it adds, each costing 1245 us, and the worst of them
        // moved 0.099 px — half the most expensive thing an event does, spent on
        // a change to antialiasing at the rim. SettleTolerance is zero for every
        // brush where that is not true, which is B45's rule kept rather than
        // relaxed.
        var settleTolerance = BrushEngine.SettleTolerance(live.Brush);
        // Asked of the tail: the walk says how many leading dabs are the very
        // same as last time, so only what follows them is compared. With
        // nothing forgiven, settled means the whole dab stopped changing, not
        // only its place - a tip that follows the stroke turns where it stands
        // (BrushEngine.SettledCount) - and the tail overload applies that rule
        // when the tolerance is zero.
        int stable, exactStable;
        if (firstWalk) stable = exactStable = dabs.Count == 0 ? 0 : 1;
        else stable = BrushEngine.StableCount(dabs, walk.Kept, walk.Replaced, settleTolerance, out exactStable);
        work += Math.Max(0, dabs.Count - walk.Kept);

        // And never past what is final by construction: the dabs that come out
        // the same with the newest few points taken away, which no point still
        // to come can reach (BrushEngine.SettledPrefix). Agreeing with the last
        // walk is not that - the perf lab had a dab three from the tip stamped
        // for good and then changed, and the stroke rendered again at pen-up.
        // A second walk, of the stroke without those points, kept and resumed
        // the same way as the first.
        //
        // Only for a stroke whose live mark can be kept. A mirrored or wrapped
        // stroke is rendered from its record at pen-up whatever happens here,
        // and its copies are drawn from the settled dabs alone - holding those
        // back by the horizon would trail every reflection four points behind
        // the pen for nothing (SymmetryLiveRegionTests).
        var points = live.Points;
        if (BrushEngine.PromotesAtPenUp(live))
        {
            var keep = points.Count - (BrushEngine.SettleHorizonPoints + Math.Max(0, _stabilizer.SmoothingHorizon));
            if (keep <= 0)
            {
                stable = 0;
                _live.HorizonAgreed = 0;
            }
            else
            {
                // Into lists the session keeps, not new ones an event: a long
                // stroke's points are past the large-object threshold (leak-hunter).
                var shorter = _live.HorizonPoints;
                TrimmedInto(shorter, points, keep);
                List<StrokePoint>? shorterRest = null;
                if (live.RestPoints is { } rest && rest.Count == points.Count)
                {
                    shorterRest = _live.HorizonRestPoints;
                    TrimmedInto(shorterRest, rest, keep);
                }
                var horizon = _live.HorizonWalk;
                var without = horizon.Of(
                    new Stroke { Tool = live.Tool, Brush = live.Brush, Points = shorter, RestPoints = shorterRest });
                // Dabs both walks kept and that agreed last time still agree.
                var known = firstWalk ? 0 : Math.Min(_live.HorizonAgreed, Math.Min(walk.Kept, horizon.Kept));
                stable = Math.Min(stable, BrushEngine.SettledPrefix(dabs, without, known, out var agreed));
                _live.HorizonAgreed = agreed;
                work += horizon.LastWalked + Math.Max(0, agreed - known);
            }
        }
        exactStable = Math.Min(exactStable, stable);
        _live.WalkWork = work;

        // **The arm, in the file, while the stroke is happening.** B322 cost a
        // whole round of captures because the tip's arm only appeared in a block
        // that needed an effect brush to say anything, so an A/B ran the same arm
        // twice and nothing said so. This is the same instrument for the same
        // reason: what the exact rule would have settled is tracked inside the
        // loop that already runs, so the report can name what the tolerance
        // bought rather than leaving it to be inferred from a ratio.
        LiveSettleTolerance = settleTolerance;
        if (_live.Dabs is not null) LiveSettledEarly.Add(Math.Max(0, stable - exactStable));
        _live.Dabs = dabs;

        if (wholeMark && _live.CoverageCanvas is { } coverage && _live.Coverage is { } buffer)
        {
            // A cut that went BACKWARDS would mean a dab already accumulated has
            // moved, and its old position is in the buffer permanently. Densify
            // looks one point ahead so a dab that survived the last point
            // survives the next, which is why StableCount is monotone in
            // practice - but "in practice" is not an invariant, and the failure
            // would be a smear nobody could trace. Rebuilding from black is
            // correct, rare, and costs one stroke's accumulation.
            if (stable < _live.StableDabs)
            {
                coverage.Clear(SKColors.Black);
                _live.StableDabs = 0;
                _live.TailRegion = null;
            }

            // 1. Take back the tail lent out last time, so its dabs stop
            //    contributing before this event's are measured.
            if (_live.TailRegion is { } handedBack && _live.TailBackup is not null)
            {
                using var restore = SKImage.FromBitmap(_live.TailBackup);
                using var src = new SKPaint { BlendMode = SKBlendMode.Src };
                coverage.DrawImage(
                    restore,
                    new SKRect(0, 0, handedBack.Width, handedBack.Height),
                    new SKRect(handedBack.Left, handedBack.Top, handedBack.Right, handedBack.Bottom),
                    src);
                coverage.Flush();
            }

            var settledCut = Math.Max(_live.StableDabs, Math.Min(stable, dabs.Count));

            // 2. Everything whose position has stopped moving, accumulated once
            //    and never again. THIS is the whole win: a stroke of twelve
            //    thousand dabs stamps the thirty that are new.
            var coverageFrom = _live.StableDabs;
            BrushEngine.AccumulateCoverage(coverage, live.Brush, dabs, coverageFrom, settledCut);

            // 2c. Symmetry's copies of the same settled dabs. Accumulated here,
            //     before the loan below, for the reason StampSettledCopies
            //     gives: a copy inside the drawn mark's tail has to be in the
            //     backup or the rollback erases it. The ink conversion waits
            //     until step 4, when every copy's coverage is final — coverage
            //     is a running maximum, so converting early in a region another
            //     copy still has to touch would read a half-built value.
            foreach (var copy in SurfaceSymmetryCopies(live))
            {
                if (copy is not { } m) continue;
                // Off the page, nothing to accumulate — see StampSettledCopies.
                if (BrushEngine.RangeBounds(dabs, coverageFrom, settledCut, live.Brush, info, m) is null) continue;
                coverage.Save();
                coverage.Concat(m);
                BrushEngine.AccumulateCoverage(coverage, live.Brush, dabs, coverageFrom, settledCut);
                coverage.Restore();
            }

            // 3. The rest on loan, so the mark reaches the pen tip.
            var lendNow = BrushEngine.RangeBounds(dabs, settledCut, live.Brush, info);
            if (lendNow is { } lending)
            {
                coverage.Flush();
                if (_live.TailBackup is null
                    || _live.TailBackup.Width < lending.Width
                    || _live.TailBackup.Height < lending.Height)
                {
                    _live.TailBackup?.Dispose();
                    _live.TailBackup = new SKBitmap(new SKImageInfo(
                        Math.Max(lending.Width, 64), Math.Max(lending.Height, 64),
                        SKColorType.Rgba8888, SKAlphaType.Premul));
                }

                // A real copy, not a subset view: ExtractSubset shares pixels,
                // which would make the backup track the buffer and the rollback
                // a no-op - the same trap the scratch's own tail records.
                using (var region = new SKBitmap())
                {
                    if (buffer.ExtractSubset(region, lending))
                    {
                        using var pixels = region.PeekPixels();
                        using var view = pixels is null ? null : SKImage.FromPixels(pixels);
                        if (view is not null)
                        {
                            using var into = new SKCanvas(_live.TailBackup);
                            using var src = new SKPaint { BlendMode = SKBlendMode.Src };
                            into.DrawImage(view, 0, 0, src);
                            into.Flush();
                        }
                    }
                }

                BrushEngine.AccumulateCoverage(coverage, live.Brush, dabs, settledCut, dabs.Count);
                coverage.Flush();
            }

            // 4. Read the changed region back out as ink. Everything the two
            //    accumulations and the restore could have touched: the newly
            //    settled dabs' reach, the region lent last time and the one lent
            //    now. Anything outside that is already correct in the scratch.
            var changed = BrushEngine.RangeBounds(dabs, _live.StableDabs, live.Brush, info);
            if (_live.TailRegion is { } before)
            {
                changed = changed is { } grown ? SKRectI.Union(grown, before) : before;
            }

            if (lendNow is { } now)
            {
                changed = changed is { } grown ? SKRectI.Union(grown, now) : now;
            }

            _live.StableDabs = settledCut;
            _live.TailRegion = lendNow;
            if (changed is { } band)
            {
                BrushEngine.CoverageToInk(_live.ScratchCanvas, buffer, live, band);
                _live.ScratchCanvas.Flush();
                _live.ScratchUsed = _live.ScratchUsed is { } prior
                    ? LivePaintSession.UnionRect(prior, band)
                    : band;
                NotePostProcessDirty(band);
            }

            // 4b. And each copy's own band, from the coverage they accumulated
            //     at 2c. Separate bands rather than one enclosing them: the
            //     copies of a radial order ring the centre, and their union is
            //     most of the page.
            foreach (var copy in SurfaceSymmetryCopies(live))
            {
                if (copy is not { } m) continue;
                if (BrushEngine.RangeBounds(dabs, coverageFrom, settledCut, live.Brush, info, m)
                    is not { } copyBand)
                {
                    continue;
                }

                BrushEngine.CoverageToInk(_live.ScratchCanvas, buffer, live, copyBand);
                _live.ScratchCanvas.Flush();
                _live.ScratchUsed = _live.ScratchUsed is { } held
                    ? LivePaintSession.UnionRect(held, copyBand)
                    : copyBand;
                NotePostProcessDirty(copyBand);
            }

            _live.DabCount = dabs.Count;
            // This route stamps the mark as one silhouette and has no settled /
            // provisional split at all, so the shape below cannot describe it.
            // Counted rather than ignored: a median taken over the handful of
            // events that DID take the other route, presented as though it
            // covered the session, is how a report comes to be confidently wrong
            // about a brush it never measured.
            LiveStampWholeMarkEvents++;
            return;
        }

        // The per-dab route, unchanged: it stamps only the dabs in its own
        // range with SrcOver, so a settled prefix was never a problem for it.
        // B293: a soft brush's footprint is accumulated once across the stroke
        // rather than rebuilt from every dab on every post-process pass, which
        // was 94% of that pass. It is a running maximum, so the same settled cut
        // and tail rollback the dab scratch uses below serve it exactly - each
        // step here has its twin a few lines down.
        var lentBefore = _live.TailRegion;
        var carriesFootprint = BrushEngine.NeedsFootprintCap(live.Brush)
            && _live.CoverageCanvas is not null
            && _live.Coverage is not null;

        // 1. Take back the tail lent out last time. Only the part of the buffer this
        // tail actually used: the backup is sized to the largest tail seen, so drawing
        // the whole thing would scale a bigger image into a smaller rect.
        var restoreAt = System.Diagnostics.Stopwatch.GetTimestamp();
        if (carriesFootprint && _live.TailRegion is { } coverLent && _live.CoverageTailBackup is not null)
        {
            // The coverage buffer may be smaller than the document (B189), and
            // the backup was taken over exactly this rectangle in exactly this
            // conversion — so the round trip is a copy either way.
            RestoreTail(_live.CoverageCanvas!, _live.CoverageTailBackup, _live.ToCoverage(coverLent));
        }

        if (_live.TailRegion is { } lent && _live.TailBackup is not null)
        {
            RestoreTail(_live.ScratchCanvas, _live.TailBackup, lent);
            _live.TailRegion = null;
        }

        StampRestoreMs.Add(Ms(restoreAt));

        // 2. Everything whose position has stopped moving, permanently.
        var settledAt = System.Diagnostics.Stopwatch.GetTimestamp();
        var settledFrom = _live.StableDabs;
        // A dab already stamped for good has changed. Its old pixels are in the
        // scratch and cannot be taken back, so what is on screen is no longer
        // what the record replays: the stroke still draws, and pen-up renders
        // the record instead of keeping this mark.
        if (stable < _live.StableDabs && !_live.SettledDabChanged)
        {
            _live.SettledDabChanged = true;
            _live.WhySettledDabChanged = firstWalk
                ? "no earlier walk"
                : $"{_live.StableDabs - stable} back from {_live.StableDabs} of {dabs.Count} at {live.Points.Count} points, "
                    + $"tolerance {settleTolerance:0.##}: {DescribeDifference([.. dabs.Take(walk.Kept), .. walk.Replaced], dabs)}";
        }
        // A mixing brush reads the ground as it goes: the scratch so far through
        // a view of its own memory, over the frame's cached bitmap (Q232). The
        // carry is checkpointed after the settled dabs and the tail continues
        // from a copy, exactly as the smudge's is (B69/B89).
        using var mixPixels = live.Brush.Mixing is null ? null : _live.Scratch?.PeekPixels();
        using var mixBeneath = mixPixels is null ? null : _live.MixBeneath?.PeekPixels();
        var mixGround = mixPixels is null
            ? default
            : new BrushEngine.MixGround(mixPixels, mixBeneath, default, _live.ScratchCanvas.TotalMatrix);
        if (mixPixels is not null)
        {
            _live.MixCarry = BrushEngine.StampMixedDabRange(
                _live.ScratchCanvas, live, dabs, _live.StableDabs, stable, mixGround, _live.MixCarry,
                _live.MixDeposits ??= new List<BrushEngine.MixDeposit>(), paperOrigin: PaperCorner);
        }
        else
        {
            BrushEngine.StampDabRange(_live.ScratchCanvas, live, dabs, _live.StableDabs, stable, paperOrigin: PaperCorner);
        }
        _live.StableDabs = Math.Max(_live.StableDabs, Math.Min(stable, dabs.Count));
        StampColourMs.Add(Ms(settledAt));
        if (carriesFootprint)
        {
            // **Timed apart, because every dab is stamped TWICE.** Once as
            // colour into the scratch and once as a footprint into the coverage
            // buffer, both document-sized. The report's ratio of medians put an
            // event's stamp at 176 us a dab where a plain StampDabRange measures
            // 45-50 on the same brush and canvas, and a second walk over the
            // same dabs is the size of the difference. Whether it IS the
            // difference is what this says.
            var footprintAt = System.Diagnostics.Stopwatch.GetTimestamp();
            BrushEngine.AccumulateFootprint(
                _live.CoverageCanvas!, live, dabs, settledFrom, stable, _live.CoverageScale, paperOrigin: PaperCorner);
            _live.CoverageCanvas!.Flush();
            StampFootprintMs.Add(Ms(footprintAt));
        }

        StampSettledMs.Add(Ms(settledAt));

        // 2c. Symmetry's copies of the same settled dabs. Before the loan
        //     below, so a copy landing inside the drawn mark's tail is in the
        //     backup and survives next event's rollback.
        StampSettledCopies(live, dabs, settledFrom, _live.StableDabs, info, carriesFootprint);

        // 3. The rest on loan, so the mark reaches the pen tip.
        // The tail - the dabs past the settled prefix, which the next point may
        // still move - is not stamped here. It is stamped when the mark is next
        // looked at (StampLiveTail), because every pointer event stamped it and
        // the next one took it straight back: three dabs of a 300 px Oil, a
        // millisecond and a half each, for a picture nobody was shown. Where it
        // will be is noted now, so the screen is told about it.
        var tailOwed = BrushEngine.RangeBounds(dabs, _live.StableDabs, live.Brush, info);
        var tailOwedBefore = _live.TailOwed;
        _live.TailOwed = tailOwed;
        var reStamped = Math.Max(0, dabs.Count - _live.StableDabs);

        // 4. Everything the three steps above could have touched: the newly
        // settled dabs' reach, the region lent last time and the one lent now.
        // Computed for every brush on this route rather than only for the
        // capping ones, because it is also what tells the post-process which
        // band it has to redo (B313) — and the pass cannot work it out for
        // itself without a second dab walk per event.
        var touched = BrushEngine.RangeBounds(dabs, settledFrom, live.Brush, info);
        if (lentBefore is { } lentWas) touched = touched is { } g ? SKRectI.Union(g, lentWas) : lentWas;
        if (tailOwedBefore is { } owedWas) touched = touched is { } g ? SKRectI.Union(g, owedWas) : owedWas;
        if (tailOwed is { } lentNow) touched = touched is { } g ? SKRectI.Union(g, lentNow) : lentNow;
        if (touched is { } dirty) NotePostProcessDirty(dirty);

        // How much of the mark is still on loan. Suspected to grow with pen
        // speed, which would make a fast stroke cost more per event than a slow
        // one for reasons nothing else in the report explains.
        var provisional = dabs.Count - _live.StableDabs;
        if (provisional > LiveWorstProvisionalTail) LiveWorstProvisionalTail = provisional;

        // B322 attempt 6: both halves as distributions, not just the worst of
        // one of them. Recorded here rather than beside each StampDabRange call
        // so a settled prefix that never moved still counts as zero — a stamp
        // that did nothing is data about whether the cost is fixed.
        LiveStampSettled.Add(Math.Max(0, _live.StableDabs - settledFrom));
        LiveStampProvisional.Add(reStamped);

        // For a brush whose only post-process is the ceiling, apply it here and
        // skip the worker entirely (B293).
        _live.FinishedBand = null;
        if (CapIsTheWholePass(live.Brush) && _live.Scratch is { } inkSource)
        {
            // Grown by how far a ceiling or a rim can be changed by a dab that
            // does not touch it: the edge a pixel is measured from moves when a
            // later dab covers it (BrushEngine.FinishReachPx).
            var changed = touched;
            var finishReach = BrushEngine.FinishReachPx(live.Brush);
            if (changed is { } grown && finishReach > 0)
            {
                grown.Inflate(finishReach, finishReach);
                changed = SKRectI.Intersect(grown, new SKRectI(0, 0, inkSource.Width, inkSource.Height));
            }
            if (changed is { Width: > 0, Height: > 0 } band)
            {
                // Noted, not done. The band is finished when the mark is next
                // looked at - a frame being composed, the pen lifting - and by
                // then it is usually several pointer events' worth, most of
                // them the same pixels: a pen reports about twice as often as a
                // screen refreshes, and when the app is behind they queue. The
                // finish is the dearest part of an event on a broad brush, and
                // done per event it was what put the app behind in the first
                // place (FinishLiveMark).
                _live.FinishedBand = band;
                _live.FinishPending = _live.FinishPending is { } waiting
                    ? LivePaintSession.UnionRect(waiting, band)
                    : band;
            }
        }

        _live.DabCount = dabs.Count;
    }

    /// <summary>
    /// Ask for a re-render of the stroke so far.
    ///
    /// Scheduling is left to the dispatcher rather than to a wall-clock
    /// throttle of our own; only one pass is ever outstanding — the flag spans
    /// the whole start → worker → finish arc, not just the dispatcher post —
    /// and a pass with nothing new to draw returns immediately.
    ///
    /// <para>
    /// <b>Input priority, and B313 is why it is no longer Background.</b> The
    /// text that stood here argued that Background "yields to pointer input, so
    /// during a fast drag the pass starts in whatever gaps exist". Measured on
    /// the owner's hand, during a fast drag there are no gaps: the report puts
    /// the wait from queued to started at a mean of 7.5 ms and a <b>worst of
    /// 3,126 ms</b>. Avalonia runs <c>Render &gt; Loaded &gt; Default &gt; Input
    /// &gt; Background</c>, so for as long as the hand keeps moving the pass is
    /// outranked by every event — which is the whole of a long fast stroke, and
    /// exactly when an artist is watching the tip.
    /// </para>
    /// <para>
    /// <b>The cost of being late compounds, which is what made it visible.</b>
    /// The pending region keeps accumulating while the pass waits, so a starved
    /// pass is no longer a band: the same capture shows a <b>360 ms</b> pass
    /// over a region that averaged <b>1.3%</b> of the mark. And a brush with an
    /// effect displays the mark as of the last completed pass
    /// (<c>ScenePassBuilder.OverlayFor</c>), so the paint simply stops at the
    /// last one until the next lands. The old comment predicted this shape
    /// precisely, as the failure of a cost-based throttle it had already
    /// rejected — <i>"the mark froze part-drawn until the pen lifted"</i> —
    /// without noticing that Background priority is a throttle too.
    /// </para>
    /// <para>
    /// <b>Input rather than Default</b>, for B73's reason: that queue is FIFO,
    /// so this lands behind the events already waiting and ahead of the ones
    /// after — the pass sees every event that has arrived, and does not jump the
    /// pen. Default sits <em>above</em> Input here and would do the latter.
    /// <see cref="FinishLivePostProcess"/> has been at Input since B189 on the
    /// identical argument, which was never carried back to the start.
    /// </para>
    /// <para>
    /// <b>What makes this affordable now and not before.</b> The reasoning for
    /// yielding was written when a pass cost 45–143 ms; B293 and B313 took it to
    /// under one. A millisecond of work between pointer events is not a throttle
    /// worth having.
    /// </para>
    /// </summary>
    private void RequestLivePostProcess()
    {
        if (_live.PostQueued) return;
        _live.PostQueued = true;
        _postQueuedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        // B331: the band as it stands when the pass is asked for. Paired with
        // the same measurement taken when it actually starts, this separates
        // the two directions of a loop nobody has been able to tell apart —
        // whether the band is large because the pass was late, or the pass was
        // late because the band was large. Everything else about that loop has
        // been inferred, and this entry has already taken the convenient
        // reading of an ambiguous pair four times in one day.
        LiveBandAtQueue.Add(AreaOf(_live.PostPending));
        Avalonia.Threading.Dispatcher.UIThread.Post(
            StartLivePostProcess, LivePostPriority);
    }

    /// <summary>
    /// Runs a live post-process work item off the UI thread. A seam because
    /// the tests need the pass deterministic — they swap in a synchronous
    /// runner, for the same reason the pacing tests drive
    /// <see cref="NoteFramePresented"/> by hand.
    /// </summary>
    internal Func<Action, System.Threading.Tasks.Task> LivePostRunner { get; set; }
        = work => System.Threading.Tasks.Task.Run(work);

    /// <summary>
    /// Snapshot the pass's inputs and hand the effects to a worker (B189).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The second capture is why this is asynchronous.</b> The pass ran on
    /// the UI thread and measured 20.13 ms mean, 196.6 ms worst, 307 times in
    /// one wet drawing session — six seconds of blocked input, sitting exactly
    /// in the event → publish segment the pen-to-screen instrument showed
    /// growing. The simulation itself is untouched: the same
    /// <c>PostProcessRegion</c> arithmetic runs over copies, and
    /// <c>ACroppedRegionPassIsBitIdenticalToTheFullOne</c> holds the output to
    /// bit-equality with the synchronous path, because live-versus-commit
    /// equality is the bar the effect-brush work settled on (B69/B89).
    /// </para>
    /// <para>
    /// <b>Everything shared is copied here, on the thread that owns it</b> —
    /// the stroke (points and brush both; the artist can retune a slider
    /// mid-stroke), the stroke's region of the dab scratch, and the region of
    /// the layer beneath that re-wetting samples
    /// (<see cref="Media.MediumSimulator.ExistingRegionNeeded"/> is the
    /// contract for how much). The worker touches only its copies, so the UI
    /// thread keeps stamping dabs and the frame cache keeps evicting without
    /// a lock anywhere.
    /// </para>
    /// </remarks>
    private void StartLivePostProcess()
    {
        // A pass reads the stroke's dabs, all of them: the tail is stamped only
        // when something looks (StampLiveTail), and this is something looking.
        StampLiveTail();

        // Measured before any early return: a pass that was queued and then
        // found nothing to do still waited, and how long it waited is the
        // question. Recorded even when it bails, or the mean would be taken
        // only over the passes that happened to get through.
        if (_postQueuedAt != 0)
        {
            var waited = (System.Diagnostics.Stopwatch.GetTimestamp() - _postQueuedAt)
                         * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            LivePostWaitTotalMs += waited;
            if (waited > LivePostWaitWorstMs) LivePostWaitWorstMs = waited;
            LivePostWaits++;
            _postQueuedAt = 0;
        }

        if (_strokeBuilder.Current is not { } live || !_strokeBuilder.IsActive
            || !NeedsLivePostProcess(live.Brush)
            || _live.PostStampedPoints == live.Points.Count // nothing new since last pass
            // The pass reads the dabs from the live scratch; the blur and
            // smudge brushes use the copy-based path instead and have none.
            || _live.Scratch is not { } dabs)
        {
            _live.PostQueued = false;
            return;
        }

        var info = new SKImageInfo(Scene.Width, Scene.Height, SKColorType.Rgba8888, SKAlphaType.Premul);

        // The same stroke, minus the opacity the compositor applies — the
        // masks stay on the overlay so they cannot be baked in twice.
        var whole = new Stroke
        {
            Tool = live.Tool,
            Color = live.Color,
            SwatchId = live.SwatchId,
            Brush = live.Brush.Clone(),
            Points = [.. live.Points],
        };
        var count = whole.Points.Count;
        // B322: the same instant, in the dab list's own unit. `count` above is
        // POINTS — see PostStampedDabs for why that distinction cost a day.
        var dabsAtPass = _live.Dabs?.Count ?? 0;

        if (BrushEngine.PostProcessBounds(whole, info) is not { } mark)
        {
            _live.PostQueued = false;
            return;
        }

        // B313: the whole mark, or only the band that has moved since the last
        // pass. Every effect here reads one pixel to write one pixel — the
        // granulation and paper fields are anchored to the document, and the
        // footprint ceiling is carried below rather than re-rendered — except
        // the wet edge, which is a blur and gets a skirt it computes and throws
        // away. A simulated medium is not band-local at all: its lattice flows
        // across the whole wet area, which is the reason this pass is
        // stroke-global in the first place.
        var stamp = System.Text.Json.JsonSerializer.Serialize(whole.Brush);
        var bandLocal = whole.Brush.Medium.Kind == MediumKind.None
            // Nothing processed yet, or a buffer that was just re-made: there is
            // no earlier pass for a band to be an increment of.
            && _live.PostUsed is not null
            // The artist moved a slider: the pass applies the current settings
            // to the whole mark, so everything outside a band would keep the old
            // ones and disagree with the commit.
            && _live.PostBrushStamp == stamp;

        var rect = mark;
        if (bandLocal)
        {
            if (_live.PostPending is not { } pending)
            {
                // The dabs have not moved since the last pass took its copy.
                _live.PostQueued = false;
                return;
            }

            // Before the halo and before the intersect, so it is the same
            // quantity the queue-time sample took (B331).
            LiveBandAtStart.Add(AreaOf(pending));

            var halo = BrushEngine.LivePassHalo(whole.Brush);
            rect = SKRectI.Intersect(
                new SKRectI(
                    pending.Left - halo, pending.Top - halo,
                    pending.Right + halo, pending.Bottom + halo),
                mark);
            if (rect.Width <= 0 || rect.Height <= 0)
            {
                _live.PostQueued = false;
                return;
            }
        }

        if (CopyRegion(dabs, rect) is not { } dabsCrop)
        {
            _live.PostQueued = false;
            return;
        }

        // Recorded here rather than at the finish, because what B313 changes is
        // how much of the mark a pass READS — and it reads it whether or not the
        // result survives long enough to be pasted.
        // Tracked independently rather than as a pair: the biggest pass and the
        // biggest mark do not have to be the same event, and pinning the mark to
        // whichever pass happened to be largest would report the mark as it was
        // three events in — which is the shape a first, whole-mark pass has.
        var passPixels = (long)rect.Width * rect.Height;
        var markPixels = (long)mark.Width * mark.Height;
        if (passPixels > LivePostWorstPixels) LivePostWorstPixels = passPixels;
        if (markPixels > LivePostWorstMarkPixels) LivePostWorstMarkPixels = markPixels;
        LivePostPixels += passPixels;
        LivePostMarkPixels += markPixels;
        _passMarkPixels = markPixels;

        // Taken now, restored if the pass never runs — a region dropped here is
        // a patch of preview nothing would ever come back to. A whole-mark pass
        // restores the whole mark rather than the band that provoked it,
        // because that is what its failure leaves unprocessed.
        var restoreIfLost = bandLocal ? _live.PostPending : mark;
        _live.PostPending = null;

        // targetPixels is the committed layer: the medium re-wets what is
        // already there, exactly as it will on commit. Copied because the
        // frame cache owns the original and may evict it mid-pass. Only a
        // medium reads it, and copying a mark-sized region every pass for a
        // brush that never looks at it was pure cost (B313).
        SKBitmap? beneathCrop = null;
        var beneathOrigin = default(SKPointI);
        if (whole.Brush.Medium.Kind != MediumKind.None
            && PaintTarget() is { } frame
            && _cache.Get(frame, Scene.Width, Scene.Height) is { } beneath)
        {
            var needed = Lightbox.Raster.Media.MediumSimulator.ExistingRegionNeeded(
                rect, Scene.Width, Scene.Height);
            beneathCrop = CopyRegion(beneath, needed);
            if (beneathCrop is not null) beneathOrigin = needed.Location;
        }

        // B293: the footprint the live path has been accumulating, cropped on the
        // thread that owns it, exactly as the dabs and the layer beneath are.
        // Absent for a brush that does not cap, and absent if the buffer is not
        // the size the pass wants - in which case the engine rebuilds and the
        // only cost is the one that was always there.
        SKBitmap? footprintCrop = null;
        var footprintSpace = Lightbox.Raster.FootprintSpace.Document;
        if (BrushEngine.NeedsFootprintCap(whole.Brush) && _live.Coverage is { } coverage)
        {
            // B189: cropped in the buffer's own pixels, which are fewer than the
            // document's when the footprint follows the compose scale. The crop
            // lands on a whole buffer pixel and the region rarely does, so the
            // sub-pixel remainder travels with it — dropping it would slide the
            // ceiling up to a document pixel and a half off the rim it caps.
            // B349: grown by the brush's reach, because the swept ceiling
            // measures each pixel's distance to the edge of the stroke's
            // support, and that edge can lie outside the pass's own rect. The
            // offset below is taken from the grown crop, so the mapping stays
            // exact whatever the crop's size.
            var reach = (int)Math.Ceiling(BrushEngine.RadiusAt(whole.Brush, 1)) + 2;
            var grown = rect;
            grown.Inflate(reach, reach);
            var cropRect = _live.ToCoverage(grown);
            footprintCrop = CopyRegion(coverage, cropRect);
            footprintSpace = new Lightbox.Raster.FootprintSpace(
                _live.CoverageScale,
                (rect.Left * _live.CoverageScale) - cropRect.Left,
                (rect.Top * _live.CoverageScale) - cropRect.Top);
        }

        // B422: the pass works in surface pixels, like the scratch it crops, but
        // the paper's grain and the medium's fields are seeded from document
        // coordinates — the commit's — so the region and both crops' corners
        // are handed over in stroke coordinates. On unmoved paper the two agree.
        var corner = PaperCorner;
        var documentRect = new SKRectI(
            rect.Left + corner.X, rect.Top + corner.Y, rect.Right + corner.X, rect.Bottom + corner.Y);
        var dabsAt = new SKPointI(rect.Left + corner.X, rect.Top + corner.Y);
        var beneathAt = new SKPointI(beneathOrigin.X + corner.X, beneathOrigin.Y + corner.Y);
        var generation = _live.PostGeneration;
        // For the lab: how much of the mark this pass reads, which is the number
        // B313 changed and B331 is about. Built here, on the UI thread, and only
        // while the log is on — the string is the only allocation and the off
        // path pays one static read.
        var perfDetail = PerfLog.On
            ? string.Create(
                System.Globalization.CultureInfo.InvariantCulture,
                $"pass={passPixels};mark={markPixels}")
            : null;
        // Read here, on the UI thread, for Work to post back through — see the
        // comment at that post.
        var uiDispatcher = Avalonia.Threading.Dispatcher.UIThread;
        try
        {
            LivePostRunner(Work);
        }
        catch
        {
            // A runner that cannot even schedule must not wedge the
            // single-flight flag — that would end wet previews for the rest of
            // the session (found by the adversarial pass). Disposing here can
            // double up with the worker's own finally when a synchronous
            // runner ran the work before throwing; SKBitmap.Dispose is
            // idempotent, so that costs nothing.
            _live.PostQueued = false;
            NotePostProcessLost(restoreIfLost);
            dabsCrop.Dispose();
            beneathCrop?.Dispose();
            footprintCrop?.Dispose();
        }
        return;

        void Work()
        {
            SKImage? processed = null;
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            // Off the UI thread; the log takes its own lock, so a worker
            // writing beside the UI thread's spans is the designed case.
            using var perf = PerfLog.Begin("live.pass", perfDetail);
            try
            {
                // The dabs are already stamped, so the pass runs the effects
                // over them rather than re-stamping every dab — the cost stops
                // growing with the length of the stroke.
                processed = BrushEngine.PostProcessRegion(
                    dabsCrop, whole, documentRect, beneathCrop, dabsAt, beneathAt,
                    footprintCrop, footprintSpace);
            }
            catch
            {
                // A preview must never take the application down; the raw dabs
                // stay visible and the next pass tries again.
            }
            finally
            {
                dabsCrop.Dispose();
                beneathCrop?.Dispose();
            }
            var costMs = (System.Diagnostics.Stopwatch.GetTimestamp() - started)
                         * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            // Input priority, not Background: the finish is a few blits, and a
            // finish starved by continuous pointer input would hold the
            // single-flight flag and stop the next pass from ever starting.
            //
            // The CAPTURED dispatcher, never the static: Work runs off the UI
            // thread, and a static Dispatcher.UIThread read there can steal
            // UI-thread ownership between two headless tests (B93 — the long
            // form is on ProjectWatcher._dispatcher).
            uiDispatcher.Post(
                () => FinishLivePostProcess(
                    processed, rect, count, generation, costMs, info, stamp, restoreIfLost,
                    dabsAtPass),
                Avalonia.Threading.DispatcherPriority.Input);
        }
    }

    /// <summary>
    /// Take the worker's result back onto the preview, or drop it if the
    /// stroke it belongs to is already over.
    /// </summary>
    private void FinishLivePostProcess(
        SKImage? processed, SKRectI rect, int count, int generation, double costMs,
        SKImageInfo computedAgainst, string brushStamp, SKRectI? restoreIfLost,
        int dabsAtPass)
    {
        _live.PostQueued = false;
        using var image = processed;
        if (image is null)
        {
            NotePostProcessLost(restoreIfLost);
            return;
        }

        // A result belonging to a stroke that is already over needs no region
        // put back — ResetPostProcess has cleared the whole ledger. One from
        // this stroke that cannot be used does.
        if (generation != _live.PostGeneration || !_strokeBuilder.IsActive) return;
        // The document changed size while the worker ran — a mid-stroke canvas
        // resize does not go through ClearLiveEffectState, so the generation
        // stamp cannot see it (found by the adversarial pass, reproduced with
        // image.resizeCanvas fired mid-stroke). The result was computed from
        // copies of the old-sized canvas and its rect describes a position in
        // it; pasting that into the new one puts the preview at the wrong
        // place. Checked against the size the copies were TAKEN at, so it
        // catches every size-changing mutation whatever path it took.
        if (Scene.Width != computedAgainst.Width || Scene.Height != computedAgainst.Height)
        {
            NotePostProcessLost(restoreIfLost);
            return;
        }

        // The trailing the artist sees, in the lab's terms: the processed mark
        // about to be shown is as of `count` points, and the pen has since
        // added these. Points, not milliseconds — the scenario knows its own
        // event rate and converts.
        if (PerfLog.On && _strokeBuilder.Current is { } current)
        {
            PerfLog.Count("live.behind", Math.Max(0, current.Points.Count - count));
        }

        var info = new SKImageInfo(Scene.Width, Scene.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
        if (_live.PostScratch is null || _live.PostScratch.Width != info.Width || _live.PostScratch.Height != info.Height)
        {
            _live.PostScratch?.Dispose();
            _live.PostScratch = new SKBitmap(info);
            _live.PostUsed = null;
        }

        using (var canvas = new SKCanvas(_live.PostScratch))
        {
            // B313: the buffer accumulates. It used to be wiped back to the
            // previous pass's rect and rewritten, which only worked because
            // every pass covered the whole mark. Bands are increments, and the
            // compositor takes the WHOLE overlay from this one buffer once any
            // pass has landed (`ScenePassBuilder.OverlayFor`) — so wiping would
            // show one band of processed mark and nothing else.
            //
            // Exactly-once still holds where bands overlap: each band is
            // processed from the pristine dab scratch and pasted with Src, so a
            // pixel covered twice is written twice with the same value rather
            // than having the effect applied to its own output.
            using var replace = new SKPaint { BlendMode = SKBlendMode.Src };
            canvas.DrawImage(image, rect.Left, rect.Top, replace);
            canvas.Flush();
        }

        _live.PostCostMs = costMs;
        _live.PostStampedPoints = count;
        _live.PostStampedDabs = dabsAtPass;
        _live.PostBrushStamp = brushStamp;
        _live.PostUsed = _live.PostUsed is { } already
            ? LivePaintSession.UnionRect(already, rect)
            : rect;
        LivePostPasses++;
        LivePostTotalMs += costMs;
        if (costMs > LivePostWorstMs)
        {
            LivePostWorstMs = costMs;
            // The geometry of the SLOWEST pass, not of the largest: those are
            // the same question only if cost follows area, and whether it does
            // is exactly what is in doubt.
            LivePostWorstMsWidth = rect.Width;
            LivePostWorstMsHeight = rect.Height;
            LivePostWorstMsMarkPixels = _passMarkPixels;
        }

        _publish.MarkDirty(rect);
        // Through the coalescing path, not straight to PublishSnapshot. A
        // direct publish here put an extra frame on the wire for every pass on
        // top of the one the pointer event had already queued, and publishing
        // faster than the compositor draws is what let the canvas free an
        // image out from under it.
        RequestSnapshot();

        // Points arrived while this pass was rendering: go round again so the
        // preview settles on the whole stroke rather than stopping wherever
        // the pen happened to be when the pass started.
        if (_strokeBuilder.Current is { } now && now.Points.Count != count)
        {
            RequestLivePostProcess();
        }
    }

    /// <summary>A real copy — <c>ExtractSubset</c> alone shares the pixels.</summary>
    private static SKBitmap? CopyRegion(SKBitmap src, SKRectI r)
    {
        if (r.Width <= 0 || r.Height <= 0) return null;
        var bmp = new SKBitmap(new SKImageInfo(r.Width, r.Height, SKColorType.Rgba8888, SKAlphaType.Premul));
        using var sub = new SKBitmap();
        if (!src.ExtractSubset(sub, r)) { bmp.Dispose(); return null; }
        using var px = sub.PeekPixels();
        using var view = px is null ? null : SKImage.FromPixels(px);
        if (view is null) { bmp.Dispose(); return null; }
        // Scoped after the early returns above: a `using var` here would
        // dispose the canvas AFTER those paths had already disposed its
        // bitmap, which is a use-after-free inside Skia's teardown.
        using (var canvas = new SKCanvas(bmp))
        {
            using var replace = new SKPaint { BlendMode = SKBlendMode.Src };
            canvas.DrawImage(view, 0, 0, replace);
            canvas.Flush();
        }
        return bmp;
    }

    /// <summary>
    /// Coalesce repaints: at most one queued snapshot at a time, published after the pointer events
    /// already waiting rather than in between them.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Input priority, and B73 is why.</b> Avalonia runs
    /// <c>Render &gt; Loaded &gt; Default &gt; Input &gt; Background</c> — <c>Default</c> is
    /// <em>above</em> <c>Input</c> here, which is the reverse of WPF, where it sits below. This was
    /// posted at <c>Default</c>, so a publish jumped ahead of every pen event already in the queue.
    /// Two consequences, and the artist feels them as one thing:
    /// </para>
    /// <para>
    /// The frame drawn was <b>already behind</b> — published before a single queued event had been
    /// handled, so the ink on screen stopped where the pen had been several events ago. And because
    /// the publish ran between events instead of after them, a burst of <em>n</em> events produced
    /// <em>n</em> publishes rather than one: measured at <b>11 events → 11 publishes</b>. A publish
    /// is the expensive half, so the faster the stroke the more the work multiplied, and the lag
    /// compounded along it. That is why the report was about <em>fast</em> strokes specifically.
    /// </para>
    /// <para>
    /// <c>Input</c> is right rather than merely lower because that queue is FIFO: this lands behind
    /// the events already waiting, so one frame covers the burst and is current — and ahead of
    /// events that arrive afterwards, so a continuous drag still renders. <c>Background</c> also
    /// drains the burst and can be starved by continuous input, which is the state an artist is in
    /// for the whole of a long stroke.
    /// </para>
    /// <para>
    /// <b>Never Render priority</b>, whatever the latency argument: jobs in the dispatcher's render
    /// phase swallow the <c>InvalidateVisual</c> they trigger, which leaves the canvas permanently
    /// un-scheduled — strokes appeared only after the next unrelated event, the "frozen cursor, no
    /// lines" bug. <c>StrokeLatencyTests</c> guards the priority from the other side.
    /// </para>
    /// </remarks>
    /// <summary>A coalesced publish is already posted, so this event joins it.</summary>
    private bool _snapshotQueued;

    private void RequestSnapshot()
    {
        if (_snapshotQueued)
        {
            // **Which gate turned this event away, and would the other one have
            // turned it away too (B178).** The cycle is 5.2 pen events long and
            // the report can name three suspects for that without being able to
            // choose between them. This is the split that chooses: a request the
            // dam would have let through, refused only because a publish is
            // already posted and has not run, is the DISPATCHER setting the
            // rate. One the dam would have held anyway is the PACING setting it,
            // whatever the post is doing.
            if (_publish.WouldHoldAnyway()) RequestsRefusedByBoth++;
            else RequestsRefusedByPost++;
            return;
        }

        // B189's other half: pace the publish to the canvas's consumption.
        // B73 made one publish cover a burst of events; this makes the bursts
        // themselves wait for the screen. Without it the first capture showed
        // publishing outrunning drawing about 2:1 at 4K — 935 of 1921 ink
        // publishes replaced before anything drew them, each having spent
        // ~27 ms of UI thread composing a frame nobody saw, while drawn
        // frames queued a mean of 93 ms. Deferring until the last publish is
        // actually on screen keeps at most one frame in flight, so a drawn
        // frame waits about one compositor pass, and the compose time of the
        // frames that would have been thrown away is handed back to the
        // dispatcher — which is what was making everything else late.
        if (_publish.CanvasIsBehind(PublishDamMs))
        {
            if (!_publish.WaitingForPresent)
            {
                DamDeferrals++;
                _damBeganAt = System.Diagnostics.Stopwatch.GetTimestamp();
            }

            _publish.WaitingForPresent = true;
            RequestsRefusedByDam++;
            ArmPublishDam();
            return;
        }

        RequestsLetThrough++;
        _snapshotQueued = true;
        // **How long the post itself waits (B178).** Nothing measured this, and
        // it is the one segment of the cycle that was never priced: the report
        // could say the stamp was cheap and the draw was prompt, and still not
        // say what the gap between them was spent on.
        var askedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        if (PublishesInline)
        {
            // The experiment arm. Publishing straight from the pointer event
            // makes the DAM the only pacer; the posted arm stacks a second one
            // in front of it, and which of the two is setting the rate is
            // exactly what this branch exists to find out.
            try
            {
                AskedToPublishTally.Add(0);
                PublishSnapshot();
            }
            finally
            {
                _snapshotQueued = false;
            }

            return;
        }

        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            _snapshotQueued = false;
            AskedToPublishTally.Add(
                (System.Diagnostics.Stopwatch.GetTimestamp() - askedAt)
                * 1000.0 / System.Diagnostics.Stopwatch.Frequency);
            PublishSnapshot();
        }, Avalonia.Threading.DispatcherPriority.Input);
    }

    /// <summary>
    /// Requests the dam turned away, requests a pending post turned away, and
    /// requests that went out — the three-way split of every
    /// <c>RequestSnapshot</c> in the session (B178).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The aggregate the report already prints cannot attribute the cycle,
    /// and it says so in two voices at once.</b> The owner's capture of
    /// 2026-08-28: 1,065 pen events, 204 publishes, a cycle of <b>29.26 ms</b>
    /// against a pen delivering every <b>5.68</b> — so about four events in five
    /// produced no publish, and nothing recorded which gate ate them. The dam's
    /// own line offered two explanations for its 27% and could not choose
    /// between them either.
    /// </para>
    /// <para>
    /// <b>Three buckets, because two would be ambiguous.</b> A request refused
    /// while a publish is posted may or may not also have been over the
    /// in-flight depth, and lumping those together would let a dispatcher
    /// finding be manufactured out of pacing. <see cref="RequestsRefusedByPost"/>
    /// counts only the ones the dam would have let through.
    /// </para>
    /// </remarks>
    internal int RequestsRefusedByDam { get; private set; }

    /// <inheritdoc cref="RequestsRefusedByDam"/>
    internal int RequestsRefusedByPost { get; private set; }

    /// <inheritdoc cref="RequestsRefusedByDam"/>
    internal int RequestsRefusedByBoth { get; private set; }

    /// <inheritdoc cref="RequestsRefusedByDam"/>
    internal int RequestsLetThrough { get; private set; }

    /// <summary>
    /// From posting the publish to the publish running — the dispatcher's own
    /// share of the cycle (B178). Zero by construction on the inline arm.
    /// </summary>
    internal Services.Tally AskedToPublishTally { get; } = new();

    /// <summary>
    /// Which publish route this view model takes (see
    /// <see cref="Rendering.PublishRoute"/>). Settable so a test can drive both
    /// arms in one process — the environment variable behind the default is
    /// read once per process and is not a seam at all.
    /// </summary>
    internal bool PublishesInline { get; set; } = Rendering.PublishRoute.Inline;

    /// <summary>
    /// Milliseconds a deferred publish will wait on a canvas that has stopped
    /// drawing before going ahead anyway.
    /// </summary>
    /// <remarks>
    /// The liveness bound, not the pacing: a hidden or minimised window draws
    /// nothing, and a publish dammed behind it forever would mean the live
    /// stroke never reaches the document's own snapshot pipeline again until
    /// pen-up. A quarter second is far above any real present interval, so it
    /// only fires when presentation has genuinely stopped.
    /// </remarks>
    internal const double PublishDamMs = 250;

    /// <summary>
    /// The canvas has drawn a published frame (see
    /// <see cref="Rendering.CanvasControl.SnapshotPresented"/>). Releases the
    /// deferred publish, if one is waiting and this is the frame it waited on.
    /// </summary>
    /// <summary>
    /// Which half of the dam is doing the work (B321).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The pacing is meant to follow the screen; the quarter-second timer is
    /// only its liveness backstop.</b> <see cref="PublishDamMs"/> says so in as
    /// many words — <i>"far above any real present interval, so it only fires
    /// when presentation has genuinely stopped"</i>. The owner's Ink capture
    /// publishes once every <b>241 ms</b>, which is that backstop and not any
    /// screen: 136 publishes over 3,675 pointer events, about four canvas
    /// updates a second while drawing.
    /// </para>
    /// <para>
    /// A coincidence of numbers is not a diagnosis, so these count it directly.
    /// If the timer is releasing most deferrals then the present notification is
    /// either not arriving or not matching, and the canvas is being paced by a
    /// constant that was never meant to pace anything.
    /// </para>
    /// </remarks>
    internal int DamReleasedByPresent { get; private set; }

    /// <summary>Deferrals released by the liveness timer instead.</summary>
    internal int DamReleasedByTimer { get; private set; }

    /// <summary>Publishes the dam actually held back.</summary>
    internal int DamDeferrals { get; private set; }

    /// <summary>How long a deferral waited before something released it.</summary>
    internal double DamHeldTotalMs { get; private set; }

    /// <summary>The longest single deferral.</summary>
    internal double DamHeldWorstMs { get; private set; }

    /// <summary>
    /// How many holds went into <see cref="DamHeldTotalMs"/> — the denominator
    /// its mean must be taken over, and nothing else (B328).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>It exists because the report divided that total by a different number
    /// and printed a mean above its own worst.</b> The denominator was
    /// <c>ByPresent + ByTimer</c>, which was every release until B321 added a
    /// third way for one to end — a pointer event asking — and on the owner's
    /// captures that third way was 66%, 73% and 76% of all releases. The
    /// printed mean came out 3-4x high: 94.28 ms where the truth was 31.73,
    /// 94.24 where it was 25.42, and 67.3 where it was 16.36 beside a worst of
    /// 47.16. It read as the dam being the largest cost in the chain, and it
    /// was quoted as one.
    /// </para>
    /// <para>
    /// So the count is incremented on the line below the total rather than
    /// derived from the release counters, which is what makes the two unable to
    /// drift again: a fourth way to release a deferral cannot be added without
    /// this moving too. It is deliberately NOT <see cref="DamDeferrals"/>
    /// either — a release with no deferral behind it returns before the total
    /// is touched, so that would be a second wrong denominator with a more
    /// plausible name.
    /// </para>
    /// </remarks>
    internal int DamHoldsTimed { get; private set; }

    private long _damBeganAt;

    /// <summary>
    /// Of the time a deferral was held, how much of it the awaited frame had
    /// already been on screen for.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The dam's own figure cannot say whether it is pacing or overhead.</b>
    /// On the owner's machine a deferral is held 54.98 ms while
    /// <c>publish -&gt; drawn</c> is 30.67, and the difference is not drawing
    /// and not composing. It is one of two things with two different fixes:
    /// the release notification queueing behind the artist's pointer events, or
    /// simply nothing asking again until the next one arrives.
    /// </para>
    /// <para>
    /// This is the second: time between the draw actually landing and the dam
    /// noticing. Waiting for a canvas that has not drawn yet is the dam doing
    /// its job; waiting after it has is the cost worth removing.
    /// </para>
    /// </remarks>
    internal double DamLateTotalMs { get; private set; }

    /// <inheritdoc cref="DamLateTotalMs"/>
    internal double DamLateWorstMs { get; private set; }

    /// <summary>Close off a deferral and record how long it lasted.</summary>
    /// <summary>How many deferrals a pointer event let through by asking (B321).</summary>
    internal int DamReleasedByEvent { get; private set; }

    private void NoteDamReleased(bool byPresent, bool byEvent = false)
    {
        if (byEvent) DamReleasedByEvent++;
        else if (byPresent) DamReleasedByPresent++;
        else DamReleasedByTimer++;
        // Stamped here rather than at the publish, because the gap between the
        // two is the thing being measured.
        DamReleasedAtTicks = System.Diagnostics.Stopwatch.GetTimestamp();
        if (_damBeganAt == 0) return;
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        var held = (now - _damBeganAt) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        DamHeldTotalMs += held;
        DamHoldsTimed++;   // B328: beside the total, so the two cannot drift.
        if (held > DamHeldWorstMs) DamHeldWorstMs = held;

        // How long the frame had already been drawn when this released. Bounded
        // by the hold itself: a draw that landed BEFORE the deferral began is
        // not this deferral's waste, it is the previous one's, and counting it
        // here would double it.
        if (_renderedAtProbe?.Invoke() is { } drawnAt && drawnAt > 0)
        {
            var late = (now - Math.Max(drawnAt, _damBeganAt))
                       * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            if (late > 0 && late <= held)
            {
                DamLateTotalMs += late;
                if (late > DamLateWorstMs) DamLateWorstMs = late;
            }
        }
        _damBeganAt = 0;
    }

    private Func<long>? _renderedAtProbe;

    /// <summary>
    /// When the canvas last finished a NEW frame, for the split above. Supplied
    /// by the window beside <see cref="SetRenderedSeqProbe"/>; absent headless,
    /// where there is no canvas and the split has nothing to say.
    /// </summary>
    internal void SetRenderedAtProbe(Func<long> probe) => _renderedAtProbe = probe;

    /// <summary>
    /// Frames allowed in flight before a publish is held (see
    /// <see cref="PublishState.InFlightDepth"/>). Settable so a test can drive
    /// both depths in one process.
    /// </summary>
    internal int InFlightDepth
    {
        get => _publish.InFlightDepth;
        set => _publish.InFlightDepth = value;
    }

    /// <summary>
    /// Let the pacing read what the canvas has drawn without waiting to be told
    /// (B321). Supplied by the window; absent headless.
    /// </summary>
    internal void SetRenderedSeqProbe(Func<long> probe) => _publish.RenderedSeqProbe = probe;

    internal void NoteFramePresented(long seq)
    {
        if (!_publish.NotePresented(seq)) return;
        NoteDamReleased(byPresent: true);
        // Through RequestSnapshot rather than straight to PublishSnapshot, so
        // the released publish still lands behind whatever pointer events are
        // already queued — B73's ordering, preserved under pacing.
        RequestSnapshot();
    }

    /// <summary>
    /// Make the dam self-releasing: a one-shot timer that flushes a deferral
    /// the canvas never comes back for.
    /// </summary>
    /// <remarks>
    /// The adversarial pass on the first draft found the hole this closes: the
    /// dam was only ever <em>checked</em>, inside <see cref="RequestSnapshot"/>,
    /// so a deferral whose interaction produced no further event — the last
    /// pointer move of a drag over a canvas that then stopped presenting — was
    /// released by nothing at all, and "250 ms at most" was quietly "until the
    /// next event, however long that is". The timer is armed once per deferral
    /// spell and re-arms itself only if the release finds the canvas behind
    /// again, so an idle application holds no ticking timer.
    /// </remarks>
    private void ArmPublishDam()
    {
        if (_publish.DamArmed) return;
        _publish.DamArmed = true;
        // A shade past the dam, so the release finds it expired rather than
        // racing it. Input priority for the reason SnapshotPresented gives.
        Avalonia.Threading.DispatcherTimer.RunOnce(
            ReleaseOverduePublish,
            TimeSpan.FromMilliseconds(PublishDamMs + 15),
            Avalonia.Threading.DispatcherPriority.Input);
    }

    /// <summary>
    /// The timer's half of the dam, a seam of its own because whether a
    /// <c>DispatcherTimer</c> ticks under a headless pump is a fact about the
    /// harness (see <c>ProjectDockerTests</c> on B61's debounce) —
    /// <c>PublishPacingTests</c> calls this directly and the one-line arming
    /// above stays untested wiring.
    /// </summary>
    internal void ReleaseOverduePublish()
    {
        _publish.DamArmed = false;
        if (!_publish.TakeDeferral()) return;
        NoteDamReleased(byPresent: false);
        // Through RequestSnapshot so a canvas that is merely slow (published
        // again inside the dam window) re-defers and re-arms rather than
        // stacking a second frame in flight.
        RequestSnapshot();
    }



    public void EndStroke()
    {
        // The pen-up hitch, whole: the append, the probe, the undo record and
        // the publish that follows. The lab reads its median and its worst.
        using var perf = PerfLog.Begin("stroke.commit");
        NoteStrokeEnded(_strokeBuilder.Current?.Points.Count ?? 0, _live.StableDabs);
        // While the stroke is still the builder's: the mark has to be finished
        // to its last dab before it can be taken as the stroke's pixels.
        PrepareLiveMark();
        var stroke = _strokeBuilder.End();
        // Before the live state is cleared: the pixels the artist is looking at,
        // if they are the ones a replay of this record would make.
        using var liveMark = stroke is null ? null : TakeLiveMark(stroke);
        // The commit's parts, for the lab: which of them a pen-up is paying for
        // (B424). Each is a static read when the log is off, like the whole.
        using (PerfLog.Begin("commit.clear")) _live.ClearEffectState();
        if (stroke is null) return;
        var target = PaintTarget();
        if (target is null) return;

        _stabilizer.End();
        LazyBrushCleared?.Invoke();
        // No smoothing here any more: the stroke in hand has held the smoothed
        // line since its first point (StrokeBuilder.Smoothing), so the line
        // that is on screen is the line that is committed.

        // Remembered for the next Shift+click. The post-processed end, not the
        // raw one, so the next segment starts exactly where this mark stops.
        _lastStrokeEnd = stroke.Points.Count > 0
            ? (stroke.Points[^1].X, stroke.Points[^1].Y)
            : null;

        // A stroke painted under a selection carries it forever (provenance).
        var clip = PrepareClipForSelection(_penPlacement);
        if (clip is not null) stroke.ClipId = clip.Value.Id;

        // Both of these were wired into EndGradient and EndShape and missed
        // here, which is the path a pen actually takes. The freeze mattered:
        // an all-layers-BAKED smudge drawn by hand never froze anything and
        // silently fell back to reading its own layer. Live hid it, because
        // the re-bake runs off the edit funnel and covered for the missing
        // call — so the half that was tested end to end worked and the half
        // that was not did not.
        FreezeSampledBackdrop(stroke);
        RememberDocumentBrush();

        // B382: on a rigged layer the pen drew on the posed picture, and the
        // record keeps rest geometry — carried back here, before the stroke
        // enters the record, so the next render puts it where the pen was.
        // After the freeze and the Shift+click anchor above on purpose: both
        // describe where the mark is on screen, which is the pen's geometry.
        // Every other layer takes the early return inside and gets null.
        var drawnAt = Skinning.UnposeDrawnStroke(stroke, Doc, target, CurrentFrameIndex, _cache.Rig);
        // Where the mark's pixels are ON SCREEN, for every repaint region
        // below: the pen's own path when the stroke was carried back to rest,
        // the stroke itself otherwise. A region taken from the rest geometry
        // would repaint where the record says and leave the pixels under the
        // pen as they were — paper, once the live scratch let go of them.
        var shown = drawnAt is null ? stroke : OnScreen(stroke, drawnAt);

        // Commit the pixels incrementally: stamp the EXACT stroke onto the
        // cached frame bitmap instead of invalidating it — invalidation would
        // replay every stroke in the frame, which is why lifting the pen used
        // to pause on drawings with many strokes. Appending the exact stroke
        // to the previously exact bitmap is the same sequence Materialize
        // would run, so the pixels stay bit-identical.
        // B236: an erasure is measured across the append, because the only
        // honest answer to "did this rub anything out" is the pixels. Opened
        // before the stamp and read after it — see StrokeChangeProbe for why
        // this is exact rather than a geometry test, and why nothing but an
        // erasure pays for it.
        // Not on a posed drawing (B382) — the SAME test AppendToFrameRender
        // applies, which matters: a frame posed by per-stroke weights on an
        // unrigged layer is not unposed here but IS invalidated there, and the
        // invalidation disposes the very bitmap a probe would be holding. On a
        // posed drawing the render is rebuilt from the record rather than
        // appended to, so there is no before/after pair to measure across; an
        // eraser there is recorded like any other mark.
        // On paper whose corner has moved the probe reads the picture in its own
        // pixels, so it is handed the corner the picture was rendered with.
        var erasure = IsErasure(stroke) && !_cache.Rig.IsPosed(target)
            ? StrokeChangeProbe.Open(stroke, _cache.Get(target, Scene.Width, Scene.Height), PaperCorner)
            : null;

        // The live mark stands for this record only if the record still walks to
        // the dabs that were drawn: smoothing at pen-up, an unposed rig and a
        // selection registered above all change it, and then the replay is the
        // mark. One walk of the stroke, against stamping it.
        LiveMark? promote = null;
        if (liveMark is not null)
        {
            if (!BrushEngine.PromotesAtPenUp(stroke))
            {
                WhyReplayed = "the record is no longer a kind that is kept";
            }
            else if ((stroke.Brush.Mixing is not null || BrushEngine.WritesTheLayerItself(stroke)) && target.HasPlacements)
            {
                // A mixing brush reads the frame under it, and while drawing
                // that frame has its placed symbols in it; a replay from the
                // record stamps the placements after the strokes, so the same
                // dab reads a different ground (adversary). Until the two
                // agree, such a stroke is replayed.
                WhyReplayed = "a brush that reads the frame, on a frame with placed symbols";
            }
            else
            {
                var recorded = BrushEngine.WalkDabs(stroke);
                if (liveMark.Dabs.SequenceEqual(recorded)) promote = liveMark;
                else WhyReplayed = DescribeDifference(liveMark.Dabs, recorded);
            }
        }
        if (promote is null && WhyReplayed is { } why) PerfLog.Mark("commit.replayed", why);
        using (PerfLog.Begin("commit.append")) AppendToFrameRender(target, stroke, promote); // pre-stroke state (record not yet updated)

        if (erasure?.ChangedNothing() == true)
        {
            DiscardErasureThatDidNothing(shown);
            return;
        }

        // Undo without snapshotting the whole document (the other pen-lift
        // pause). The frame is resolved by id at apply/revert time: a
        // snapshot-undo in between replaces the doc instance tree.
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
                label: "Stroke",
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
                // B327. The revert takes one stroke back out, so the only pixels
                // that can move are the ones that stroke could reach — which is
                // the same rectangle the canvas dirty region below is built from.
                repaintBounds: RepaintBoundsOf(shown));
        }
        finally
        {
            _committingScopedEdit = false;
        }
        _dirtyThumbIds.Add(target.Id);
        // Only the stroke's own neighbourhood changed: the layer gained the
        // committed pixels and the live scratch stopped contributing there.
        var commitInfo = new SKImageInfo(Scene.Width, Scene.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
        using (PerfLog.Begin("commit.bounds"))
        {
            // CommitRegion, not CommitBounds: a mirrored or wrapped copy lands
            // outside the authored mark's rectangle, and the committed layer
            // has to repaint there too once the live layer lets go (B424).
            if (BrushEngine.CommitRegion(shown, commitInfo, PaperCorner) is { } touched) _publish.MarkDirty(touched);
            else _publish.InvalidateWholeCanvas();
        }
        PublishSnapshot();
        RefreshThumbnailsWhenThePenRests();
    }

    private bool _thumbsWaitForRest;

    /// <summary>
    /// The timeline, layer and navigator thumbnails after a stroke — once the
    /// pen is resting, not inside pen-up.
    /// </summary>
    /// <remarks>
    /// They cost 15 to 16 ms at every pen-up on the baseline (perf lab,
    /// 2026-10-10), a whole refresh spent on pictures the artist is not looking
    /// at while the next stroke of a hatch is already starting. Posted behind
    /// pointer input (ThumbnailWorker.PostAtRest), so the next stroke goes first; if the pen is down
    /// again when it runs it does nothing, and that stroke's own pen-up asks
    /// again — the drawing is still marked dirty.
    /// </remarks>
    private void RefreshThumbnailsWhenThePenRests()
    {
        // No dispatcher to wait on (a headless test, a tool): now, as before.
        if (Services.ThumbnailWorker.PostAtRest is not { } post)
        {
            RefreshThumbnails();
            return;
        }
        if (_thumbsWaitForRest) return;
        _thumbsWaitForRest = true;
        post(() =>
        {
            _thumbsWaitForRest = false;
            if (_strokeBuilder.Current is not null) return;
            RefreshThumbnails();
        });
    }

    /// <summary>
    /// The stroke as it stands on screen: the record's stroke with the pen's
    /// own points in place of the rest geometry B382 wrote back (brush, clip
    /// and everything else shared, so a reach or a footprint reads the same).
    /// </summary>
    private static Stroke OnScreen(Stroke stroke, List<StrokePoint> drawnAt)
    {
        var copy = stroke.Clone(newId: false);
        copy.Points = drawnAt;
        return copy;
    }

    /// <summary>The two ways a stroke takes paint away rather than adding it.</summary>
    private static bool IsErasure(Stroke stroke) =>
        stroke.Tool is ToolKind.Eraser or ToolKind.ClearRegion;

    /// <summary>
    /// Throw away an erasure that rubbed nothing out, and the cel it keyed on
    /// its way in (B236).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Nothing is recorded and nothing is undone</b>, which is the owner's
    /// rule: <i>"erasing something that wasn't there to begin with should not be
    /// kept — not as a stroke, not in the undo history. It did nothing to
    /// nothing."</i> The consequence is worth stating plainly: Ctrl+Z after a
    /// no-op erase takes back whatever you did <em>before</em> it, because as
    /// far as the document is concerned the erase never happened.
    /// </para>
    /// <para>
    /// <b>The frame render is left exactly as it is, on purpose.</b> The stroke
    /// has already been appended to the cached bitmap and the tiles — and the
    /// probe has just proved that append changed not one byte, so there is
    /// nothing to roll back. Rebuilding the frame here would cost a full replay
    /// to reach the picture already on screen.
    /// </para>
    /// <para>
    /// <b>The publish still happens.</b> The live scratch was drawing the
    /// erase-in-progress and has to stop; the thumbnails do not, because the
    /// drawing they show is unchanged.
    /// </para>
    /// </remarks>
    private void DiscardErasureThatDidNothing(Stroke stroke)
    {
        // The mark was appended to the cached bitmap, so its old pixels are
        // held (Q167) — and no step is going to be pushed to file them under.
        // Left pending they would be promoted by whichever edit commits next.
        // MarkSnapshot.Swap would refuse them on the frame and the region, but
        // an unowned patch waiting for somebody else's revision is the shape of
        // bug that only shows up once those two checks stop agreeing.
        _markSnapshots.Discard();
        // The cel goes back to being a hold. No refresh call here on purpose:
        // DiscardStep raises the editor's Changed event, which is the same
        // signal the keying itself fired, so everything that reacted to the
        // cel appearing reacts to it going away. Growth too, newest first.
        TakeBackUnusedKey();

        var commitInfo = new SKImageInfo(Scene.Width, Scene.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
        if (BrushEngine.CommitBounds(stroke, commitInfo, PaperCorner) is { } touched) _publish.MarkDirty(touched);
        else _publish.InvalidateWholeCanvas();
        PublishSnapshot();

        AiStatus = "That erased nothing, so nothing was recorded.";
    }
}
