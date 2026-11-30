using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using Lightbox.App.Controls;
using Lightbox.App.Docking;
using Lightbox.App.Services;
using Lightbox.App.ViewModels;
using Lightbox.Core.Documents;
using Lightbox.Core.Projects;
using Lightbox.Core.Serialization;
using static Lightbox.App.Views.PlacementChoiceDialog;

namespace Lightbox.App.Views;

/// <summary>Part of the MainWindow code-behind — see MainWindow.axaml.cs.</summary>
/// <remarks>
/// Split out of <c>MainWindow.axaml.cs</c> under Q76, which was 5,706 lines across 37
/// sections with 79% of its fields touched by exactly one of them. Every field this
/// file uses is either declared here or in the shared block at the top of
/// <c>MainWindow.axaml.cs</c>. See <c>docs/DESIGN-mainviewmodel-decomposition.md</c>.
/// </remarks>
public partial class MainWindow : IFollowsUiScale
{
    // ---- the workspace -------------------------------------------------------



    /// <summary>
    /// Tell the publisher how to pace itself to this canvas.
    /// </summary>
    /// <remarks>
    /// <b>B189</b> gave it the signal: the publisher holds its coalesced
    /// publishes until the canvas has actually drawn the last one, and
    /// <c>SnapshotPresented</c> is how it learns that. <b>B321</b> gave it the
    /// same truth without the dispatcher hop, for when the dam is deciding
    /// mid-stroke and the message has not had a turn yet.
    /// </remarks>
    private void WireCanvasPacing()
    {
        Canvas.SnapshotPresented += seq => _vm.NoteFramePresented(seq);
        _vm.SetRenderedSeqProbe(() => Canvas.LastRenderedSeq);
        _vm.SetRenderedAtProbe(() => Canvas.LastRenderedAtTicks);
    }

    private void InitialisePanels()
    {
        foreach (var panel in PanelPool.Children.OfType<Docker>().ToList())
        {
            _panels[panel.PanelId] = panel;
            // Picking a tab shows it and hides its siblings. Through the view
            // model rather than the layout, so it marks the workspace dirty like
            // any other rearrangement.
            panel.TabPicked += (_, id) => _vm.Workspace.Activate(id);
            panel.PanelDragStarted += (p, e) => BeginPanelDrag(p, e, wholeGroup: false);
            panel.GroupDragStarted += (p, e) => BeginPanelDrag(p, e, wholeGroup: true);
            // The float button follows movability: the timeline cannot leave
            // the bottom, so it offers no way to try.
            panel.CanFloat = DockPanels.Of(panel.PanelId).Movable;
            panel.FloatToggleRequested += OnFloatToggle;
            panel.HeaderMenuRequested += (p, subject) => HeaderMenuFor(p, subject).Open(p);
            panel.CollapseRequested += (p, collapse) => _vm.Workspace.SetCollapsed(p.PanelId, collapse);
        }
        foreach (var strip in Strips())
        {
            strip.Value.Side = strip.Key;
            strip.Value.ExtentsChanged += () => _vm.Workspace.Touch();
        }
        UiScale.Follow(this);
        ApplyRailLimits(UiScale.Current);
    }

    /// <summary>The tool rail's drag range at 100%, from the column in MainWindow.axaml.</summary>
    private const double RailMinWidth = 40, RailMaxWidth = 220;

    /// <summary>
    /// Set the rail's drag range for a scale from its 100% values.
    /// </summary>
    /// <remarks>
    /// From the constants, never by ratio: the column starts <c>Auto</c>, which
    /// the ratio rescale skips, so ratio-scaling the limits only after a drag
    /// left them out of step — 220 px at 150% is 147 units in the rail's own
    /// space, short of the 150 the labelled layout needs, and a round trip of
    /// scale changes did not come back to 220.
    /// </remarks>
    private void ApplyRailLimits(double scale)
    {
        var rail = WorkArea.ColumnDefinitions[0];
        rail.MinWidth = RailMinWidth * scale;
        rail.MaxWidth = RailMaxWidth * scale;
    }

    /// <summary>
    /// The interface scale moved: give every scaled region the room it now
    /// needs (Q200).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>By ratio, from what is on screen, rather than by laying the
    /// workspace out again.</b> A sidebar dragged wider is not written back
    /// into the layout until something rebuilds it, so re-running the layout
    /// here would quietly undo the artist's drag every time they nudged the
    /// slider. Multiplying what is there keeps it.
    /// </para>
    /// <para>
    /// The tool rail is the same story with one difference: until it is
    /// dragged its column is <c>Auto</c> and follows its scaled content by
    /// itself, so only a dragged, pixel-wide rail needs the ratio.
    /// </para>
    /// </remarks>
    void IFollowsUiScale.OnUiScaleChanged(double old, double now)
    {
        var ratio = now / old;
        var rail = WorkArea.ColumnDefinitions[0];
        if (rail.Width.IsAbsolute && rail.Width.Value > 0)
        {
            rail.Width = new GridLength(rail.Width.Value * ratio, GridUnitType.Pixel);
        }
        ApplyRailLimits(now);
        Rescale(WorkArea.ColumnDefinitions[2], ratio);
        Rescale(WorkArea.ColumnDefinitions[6], ratio);
        Rescale(RootGrid.RowDefinitions[0], ratio);
        Rescale(CentreColumn.RowDefinitions[2], ratio);
        foreach (var window in _floating.Values) window.Rescale(old, now);
    }

    private static void Rescale(ColumnDefinition col, double ratio)
    {
        if (!col.Width.IsAbsolute || col.Width.Value <= 0) return;
        col.MinWidth *= ratio;
        if (!double.IsPositiveInfinity(col.MaxWidth)) col.MaxWidth *= ratio;
        col.Width = new GridLength(col.Width.Value * ratio, GridUnitType.Pixel);
    }

    private static void Rescale(RowDefinition row, double ratio)
    {
        if (!row.Height.IsAbsolute || row.Height.Value <= 0) return;
        row.MinHeight *= ratio;
        if (!double.IsPositiveInfinity(row.MaxHeight)) row.MaxHeight *= ratio;
        row.Height = new GridLength(row.Height.Value * ratio, GridUnitType.Pixel);
    }

    private IEnumerable<KeyValuePair<DockSide, DockStrip>> Strips()
    {
        yield return new(DockSide.Left, LeftStrip);
        yield return new(DockSide.Right, RightStrip);
        yield return new(DockSide.Top, TopStrip);
        yield return new(DockSide.Bottom, BottomStrip);
    }

    /// <summary>
    /// Rebuild every strip from the layout.
    ///
    /// Wholesale rather than incremental on purpose: reparenting seven controls
    /// costs nothing next to a layout pass, and it means the window never has
    /// to work out what changed — only what the layout now says. Docking bugs
    /// that survive this are bugs in the model, which is tested without a
    /// window at all.
    /// </summary>
    /// <summary>
    /// Put the canvas framing down on the tab being left, and pick up the one
    /// belonging to the tab being entered.
    /// </summary>
    /// <remarks>
    /// <b>B67.</b> A document nobody has framed yet opens fitted rather than at
    /// whatever the last one was left at — which is the reported defect, and is
    /// why the stored value is nullable rather than defaulted.
    /// </remarks>
    private void CarryTheViewBetweenTabs(ViewModels.DocumentTab? leaving, ViewModels.DocumentTab arriving)
    {
        if (leaving is not null) leaving.State.View = Canvas.Framing;
        if (arriving.State.View is { } framed) Canvas.Framing = framed;
        else Canvas.ResetView();
    }

    /// <summary>
    /// What the document says about which panels it can use, as
    /// <see cref="IsPanelUsable"/> reads it.
    /// </summary>
    private (bool Project, bool Timeline) DockedFor() => (_vm.HasProject, _vm.ShowTimeline);

    /// <summary>
    /// The <see cref="DockedFor"/> answer the dock was last built for.
    /// </summary>
    /// <remarks>
    /// <b>B489.</b> A rebuild detaches and reattaches every docker, which
    /// throws away the Layers docker's row containers and every tab strip.
    /// The view model raises <c>ShowTimeline</c> on every tab switch, so
    /// without this a switch to a 31-layer document re-created 1,457 visuals
    /// for a layout that had not changed. It also no longer activates every
    /// floating panel's window on each switch, which took the focus away from
    /// the main window.
    /// </remarks>
    private (bool Project, bool Timeline) _dockedFor;

    private void ApplyDockLayout()
    {
        var layout = _vm.Workspace.Layout;

        // Off for every panel, then on for the ones a strip shows: a docker
        // parked, floating or moved to the bottom must not keep a chevron, or
        // a collapse, from the side it left.
        foreach (var panel in _panels.Values)
        {
            panel.IsCollapsed = false;
            panel.CanCollapse = false;
        }

        foreach (var (side, strip) in Strips())
        {
            // One control per slot — the one showing. The others in the slot are
            // its tabs and stay parked, so a hidden tab costs nothing but a word
            // in a header, which is the whole point of tabbing.
            var panels = new List<Docker>();
            foreach (var slot in layout.SlotsIn(side))
            {
                var usable = slot.Where(IsPanelUsable).ToList();
                if (usable.Count == 0) continue;

                // The active member may be one the document cannot use — a
                // project panel with no project. Fall back rather than leave
                // the slot blank.
                var active = usable.Contains(layout.ActiveOf(slot)) ? layout.ActiveOf(slot) : usable[0];
                var panel = _panels[active];
                // One call, not two assignments: between them the strip holds a
                // new tab list against an old active id, and the docker used to
                // read that as a click. See Docker.ShowTabs and B132.
                //
                // A slot of ONE also gets the list — the owner wants the tabbed
                // header even when a docker stands alone, so every panel wears
                // one treatment and dropping another onto it reads as joining
                // tabs that are already there.
                panel.ShowTabs(usable.Select(DockPanels.Of).ToList(), active);
                panel.CanCollapse = layout.CanCollapse(active);
                // From the whole slot, not the tabs shown: a timeline hidden
                // because the document cannot use it is still in the group, and
                // a group holding it does not move (DockLayout.DockGroup).
                panel.CanDragGroup = slot.All(m => DockPanels.Of(m).Movable);
                panel.IsCollapsed = layout.IsCollapsed(active);
                panels.Add(panel);
            }
            foreach (var panel in panels)
            {
                Detach(panel);
                panel.IsFloating = false;
            }
            strip.Rebuild(panels, layout);
            // The cap comes from the panels actually shown, not from the ones
            // the layout lists: a project panel with no project is not in the
            // strip, so it should not be lifting the strip's ceiling.
            SizeArea(side, layout, DockPanels.CapOf(panels.Select(p => p.PanelId)), panels.Count > 0);
        }

        // Anything not in a strip goes back to the pool, or into its own
        // window. Parking rather than destroying is what makes closing a panel
        // and reopening it a no-op rather than a reset.
        foreach (var (id, panel) in _panels)
        {
            var side = layout.SideOf(id);
            if (side == DockSide.Floating && IsPanelUsable(id)) ShowFloating(id, panel, layout);
            else if (panel.Parent is null) Park(panel);
        }
        foreach (var id in _floating.Keys.ToList())
        {
            if (layout.SideOf(id) != DockSide.Floating || !IsPanelUsable(id)) CloseFloating(id);
        }

        ApplyOverlayLayout();
        // Last, so a rebuild that throws part way is tried again by the next
        // notification instead of being remembered as done.
        _dockedFor = DockedFor();
    }

    // ---- workspace commands ----------------------------------------------------

    /// <summary>Show the artist where the crash reports and the log are.</summary>
    /// <remarks>
    /// The folder rather than a message naming it: a path an artist has to
    /// retype is a path they will not use, and this is the moment they are
    /// already looking for the file. <c>FileReveal</c> knows how each desktop
    /// spells this and promises not to throw.
    /// </remarks>
    private void OnOpenDiagnosticsFolder(object? sender, RoutedEventArgs e)
    {
        var folder = _vm.DiagnosticsFolder;
        // The folder is created when something is first written to it, which
        // on a healthy installation may be never. Opening nothing would look
        // broken, so make it rather than explain it.
        try { System.IO.Directory.CreateDirectory(folder); }
        catch (Exception ex) { Rendering.CanvasControl.LogDiag("diagnostics-folder", ex); }

        if (!Services.FileReveal.Open(folder))
        {
            _vm.AiStatus = $"Could not open the folder — it is at {folder}";
        }
    }

    /// <summary>
    /// The weak wrapper this window's backend-report subscription lives in —
    /// held so OnClosed can detach the same delegate it attached, and so the
    /// wrapper can unsubscribe itself if the window is collected unclosed
    /// (B281; the test suite never closes its windows).
    /// </summary>
    private Action? _backendDetected;

    /// <summary>
    /// Subscribe the startup render report to <c>BackendDetected</c>. The
    /// backend is only knowable once a frame has been drawn, so the report
    /// waits for that rather than for construction — and the event is static
    /// while the handler wants the window, so a plain instance subscription
    /// outlives the window and keeps it alive. The first defence was "detached
    /// in OnClosed", which holds only for windows somebody closes, and the
    /// test suite constructs thousands it never closes: B281's heap dump found
    /// gigabytes of test MainWindows — visual trees, server compositors and
    /// all — hanging off this one static's invocation list. So the
    /// subscription holds the window WEAKLY and unsubscribes itself once the
    /// window is collected; OnClosed below still detaches eagerly for the
    /// windows that do close.
    /// </summary>
    private void WireBackendReport()
    {
        // The closure reads only locals — weakSelf and its own delegate — and
        // that is load-bearing, not style: the first version unsubscribed via
        // the `_backendDetected` FIELD, and reading an instance field makes the
        // compiler capture `this`, so the "weak" wrapper strongly held the
        // window it existed to release. A heap dump of the suite found all 153
        // window carcasses hanging off exactly that captured `this`.
        var weakSelf = new WeakReference<MainWindow>(this);
        Action? handler = null;
        handler = () =>
        {
            if (weakSelf.TryGetTarget(out var self)) self.WriteStartupRenderReport();
            else Rendering.CanvasControl.BackendDetected -= handler;
        };
        _backendDetected = handler;
        Rendering.CanvasControl.BackendDetected += handler;
    }

    /// <summary>Let go of the static subscription this window took out.</summary>
    protected override void OnClosed(EventArgs e)
    {
        Rendering.CanvasControl.BackendDetected -= _backendDetected;
        UiScale.Unfollow(this);
        base.OnClosed(e);
    }

    /// <summary>
    /// Gather what the render report needs from the places that own each fact.
    /// </summary>
    /// <remarks>
    /// Assembled here rather than inside <c>RenderReport</c> so that class reaches
    /// into nothing: the backend is a static on the canvas, the frame's state is
    /// the canvas's, and the document and quality belong to the view model. A
    /// diagnostic that reaches across the app to collect itself is a diagnostic
    /// that breaks when any of them move.
    /// </remarks>
    /// <summary>
    /// Hand the canvas the nodes to draw, or nothing when isolation ends.
    /// </summary>
    /// <remarks>
    /// Derived from the session on every change rather than kept in step by
    /// hand. The session is the single source — the overlay is a view of it, and
    /// the hit test the artist's pointer meets is the session's own, so the two
    /// cannot disagree about where a node is.
    /// </remarks>
    private void PublishPathNodes()
    {
        if (_vm.PathEdit is not { } session)
        {
            // Nothing isolated: show what the white arrow is hovering, if
            // anything. Same channel as isolation and the pen, because it is
            // the same overlay and only one of the three can be live — see
            // PublishPenPath for why two node lists would be a question with no
            // answer. Nothing is drawn selected: a hover is a preview of what
            // is there, not a claim about what is picked.
            Canvas.SetPathTrace(null);
            Canvas.SetPathNodes(HoverGlyphs());
            return;
        }

        // The line's shape while a drag has it somewhere its ink is not: the
        // raster stroke cannot follow until the commit (invariant 6), the trace
        // can. Nothing once they agree — see PathEditTrace.
        Canvas.SetPathTrace(_vm.PathEditTrace);

        var glyphs = new List<Rendering.CanvasControl.PathNodeGlyph>(session.NodeCount);
        for (var i = 0; i < session.Path.Nodes.Count; i++)
        {
            var n = session.Path.Nodes[i];
            glyphs.Add(new Rendering.CanvasControl.PathNodeGlyph(
                n.X, n.Y, n.InX, n.InY, n.OutX, n.OutY, n.Corner, session.IsNodeSelected(i)));
        }
        Canvas.SetPathNodes(glyphs);
    }

    /// <summary>The hovered line's points, or null when nothing is hovered.</summary>
    private IReadOnlyList<Rendering.CanvasControl.PathNodeGlyph>? HoverGlyphs()
    {
        if (_vm.PathHover is not { } hover) return null;

        var glyphs = new List<Rendering.CanvasControl.PathNodeGlyph>(hover.Path.Nodes.Count);
        foreach (var n in hover.Path.Nodes)
        {
            glyphs.Add(new Rendering.CanvasControl.PathNodeGlyph(
                n.X, n.Y, n.InX, n.InY, n.OutX, n.OutY, n.Corner, Selected: false));
        }
        return glyphs;
    }

    /// <summary>
    /// Hand the pen's path to the canvas: the traced shape and its nodes.
    /// </summary>
    /// <remarks>
    /// <b>Through the same node channel as isolation</b>, because they are the
    /// same overlay and only one can be live at a time — the pen finishes its
    /// path when the tool changes, and isolation ends the same way. Two
    /// independent node lists would mean deciding which wins, which is a
    /// question with no answer that would show up on screen as both.
    /// <para>
    /// The node the pointer is shaping carries the handles, so it is the one
    /// marked selected — that is exactly the rule <c>DrawPathNodes</c> uses, and
    /// making it the <em>last</em> node rather than the shaped one would draw
    /// handles for a node nobody is holding.
    /// </para>
    /// </remarks>
    private void PublishPenPath()
    {
        if (_vm.Pen is not { NodeCount: > 0 } session)
        {
            Canvas.SetPenPreview(null);
            if (!_vm.PathEditActive) Canvas.SetPathNodes(null);
            return;
        }

        Canvas.SetPenPreview(session.Preview());

        var live = session.Shaping >= 0 ? session.Shaping : session.NodeCount - 1;
        var glyphs = new List<Rendering.CanvasControl.PathNodeGlyph>(session.NodeCount);
        for (var i = 0; i < session.Path.Nodes.Count; i++)
        {
            var n = session.Path.Nodes[i];
            glyphs.Add(new Rendering.CanvasControl.PathNodeGlyph(
                n.X, n.Y, n.InX, n.InY, n.OutX, n.OutY, n.Corner, i == live,
                // The closing indicator: ring the first node while a click
                // would join the path back to it.
                CloseHint: i == 0 && _vm.PenWouldClose));
        }
        Canvas.SetPathNodes(glyphs);
    }

    private Services.RenderReport.Facts RenderFacts()
    {
        var totals = Canvas.PresentedFrameTotals;
        return new Services.RenderReport.Facts(
            Rendering.CanvasControl.GraphicsBackend,
            Rendering.CanvasControl.SoftwareRendering,
            totals.OnGpu,
            totals.GpuFailed,
            Rendering.CanvasControl.MaxTextureSize,
            _vm.ReportDocWidth,
            _vm.ReportDocHeight,
            _vm.ReportDisplayScale,
            // The report mostly describes playback, so when a playback quality
            // is set the string has to say which quality the run actually used.
            _vm.PlaybackQuality is { } playbackQuality
                ? $"{_vm.CanvasQuality} while drawing, {playbackQuality} in playback"
                : _vm.CanvasQuality.ToString(),
            _vm.ReportComposeScale,
            Rendering.CanvasControl.DurableFrameEnabled,
            totals.Presents > 0,
            _vm.ReportTileFallbacks,
            _vm.Prewarm,
            _vm.PlaybackPacing,
            Canvas.PresentWait,
            _vm.TickProfile.Snapshot(),
            _vm.TickProfile.Ticks,
            _vm.FrameCacheTraffic,
            (_vm.FrameRegionRepaints, _vm.FrameRenderDrops),
            _vm.FrameDropCallers,
            _vm.SlowBuilds,
            _vm.InkAuditResult,
            ViewModels.MainViewModel.AppStartedAt,
            _vm.StrokeLog,
            (_vm.StampRestoreMs.MedianMs, _vm.StampSettledMs.MedianMs, _vm.StampBackupMs.MedianMs,
             _vm.StampTailMs.MedianMs, _vm.StampTailMpx.MedianMs, _vm.StampTailMpx.PercentileMs(0.9),
             _vm.StampColourMs.MedianMs, _vm.StampFootprintMs.MedianMs,
             _vm.LiveFootprintScaleUsed,
             _vm.LiveSettleTolerance, _vm.LiveSettledEarly.MedianMs),
            _vm.SlowBuildLog,
            _vm.StallCensus,
            _vm.PreviewGaps,
            _vm.FrameCacheMissLog,
            _vm.SceneShape,
            Canvas.AnimationFrames,
            // The work the tick breakdown cannot see: drawing the composited
            // frame to the screen happens outside the tick entirely (B161).
            _vm.Performance.FrameMs,
            Canvas.TextureResidency,
            GpuComposite.OptedIn,
            _vm.FramesReused,
            _vm.FlattenCacheTraffic,
            _vm.AwaitingUnpinBytes,
            _vm.PinnedBitmaps,
            _vm.TileStoreBytes,
            Rendering.StrokeToScreen.Shared.Snapshot,
            (_vm.LivePostPasses, _vm.LivePostTotalMs, _vm.LivePostWorstMs,
             _vm.LivePostWaits, _vm.LivePostWaitTotalMs, _vm.LivePostWaitWorstMs,
             _vm.LivePostPixels, _vm.LivePostMarkPixels,
             _vm.LivePostWorstMsWidth, _vm.LivePostWorstMsHeight,
             _vm.LivePostWorstMsMarkPixels, _vm.LiveWorstProvisionalTail),
            (_vm.LiveTipDrawn, _vm.LiveTipTooFarBehind, _vm.LiveTipNoPass,
             _vm.LiveTipOutstanding.MedianMs, _vm.LiveTipOutstanding.WorstMs,
             _vm.LiveTipOutstanding.PercentileMs(0.9), _vm.LiveTipOutstanding.PercentileMs(0.99),
             _vm.LiveTipStampMs.MedianMs, _vm.LiveTipStampMs.WorstMs,
             _vm.LiveTipNewDabs.MedianMs, _vm.LiveTipNewDabs.PercentileMs(0.9),
             _vm.LiveTipNewDabs.WorstMs,
             _vm.LiveTipAdded, _vm.LiveTipRebuilt,
             _vm.LiveTipDabsAdded.MedianMs, _vm.LiveTipDabsRebuilt.MedianMs,
             _vm.LiveTipDabsStamped.MedianMs, _vm.LiveTipMarginalMs,
             _vm.ReportTipScale),
            (_vm.LiveStampSettled.MedianMs, _vm.LiveStampSettled.PercentileMs(0.9),
             _vm.LiveStampProvisional.MedianMs, _vm.LiveStampProvisional.PercentileMs(0.9),
             _vm.LiveStampProvisional.WorstMs, _vm.LiveStampProvisional.Count,
             _vm.LiveStampWholeMarkEvents,
             _vm.LiveBandAtQueue.MedianMs, _vm.LiveBandAtStart.MedianMs,
             _vm.LiveBandAtStart.Count),
            (_vm.DamDeferrals, _vm.DamReleasedByPresent, _vm.DamReleasedByTimer,
             _vm.DamHoldsTimed,
             _vm.DamHeldTotalMs, _vm.DamHeldWorstMs,
             _vm.DamLateTotalMs, _vm.DamLateWorstMs, _vm.DamReleasedByEvent),
            (_vm.CycleTally.MedianMs, _vm.CycleTally.MeanMs, _vm.CycleTally.Count,
             _vm.ReleaseToPublishTally.MedianMs, _vm.ReleaseToPublishTally.MeanMs,
             _vm.EventIntervalTally.MedianMs, _vm.EventIntervalTally.Count,
             _vm.RequestsRefusedByDam, _vm.RequestsRefusedByPost,
             _vm.RequestsRefusedByBoth, _vm.RequestsLetThrough,
             _vm.AskedToPublishTally.MedianMs, _vm.AskedToPublishTally.MeanMs,
             _vm.AskedToPublishTally.WorstMs),
            (_vm.ComposeCount, _vm.ComposeTotalMs, _vm.ComposeWorstMs,
             _vm.ComposeMedianMs, _vm.ComposeMeanIsDistorted),
            (_vm.BuildDescribeMs, _vm.BuildComposeMs, _vm.BuildHandoffMs),
            _vm.WorstBuild,
            _vm.ReportPublishTally);
    }

    /// <summary>
    /// Write the startup report once the backend is knowable — which is the first
    /// frame, not construction: before anything is drawn there is no lease and so
    /// no answer to the only question this report exists to settle.
    /// </summary>
    private void WriteStartupRenderReport()
    {
        try
        {
            Services.RenderReport.WriteStartup(RenderFacts());
        }
        catch (Exception ex)
        {
            Rendering.CanvasControl.LogDiag("render-report-startup", ex);
        }
    }

    /// <summary>
    /// Write a full report, running the upload probe inside a lease first.
    /// </summary>
    /// <remarks>
    /// The probe needs the compositor's context, which only exists inside a draw
    /// operation, so this queues it and writes when it comes back. If no frame
    /// arrives — a hidden window — the report is still written, without a probe,
    /// because the facts and the session totals are most of its value.
    /// </remarks>
    /// <summary>
    /// Start or stop keeping the last published frames and the buffers behind
    /// them.
    /// </summary>
    private void OnToggleFrameCapture(object? sender, RoutedEventArgs e)
    {
        var on = sender is MenuItem { IsChecked: true };
        _vm.Capture.Arm(on);
        _vm.AiStatus = on
            ? "Recording frames. Draw until the problem shows, then press F10."
            : "Stopped recording frames. F10 still writes out what was recorded.";
    }

    /// <summary>
    /// Write the recorded frames out. Bound to F10 as well as to the menu, for
    /// the reason <c>ShortcutMap</c> gives: the artifact is mid-stroke and a
    /// trip to a menu is a trip away from it.
    /// </summary>
    private void OnWriteFrameCapture(object? sender, RoutedEventArgs e) => WriteFrameCapture();

    /// <inheritdoc cref="OnWriteFrameCapture"/>
    internal void WriteFrameCapture()
    {
        if (!_vm.Capture.Armed && _vm.Capture.Recorded == 0)
        {
            _vm.AiStatus = "Nothing recorded — turn on Help ▸ Record frames while drawing first";
            return;
        }
        var path = _vm.Capture.Write(Services.DiagnosticLog.Directory);
        _vm.AiStatus = path is null
            ? "Could not write the frame capture"
            : $"{_vm.Capture.Recorded} frames recorded, the last few written to {path}";
    }

    private void OnWriteRenderReport(object? sender, RoutedEventArgs e)
    {
        var t = Canvas.PresentedFrameTotals;
        var totals = new Services.RenderReport.Totals(
            t.Presents, t.Full, t.Free, t.Patched, t.IfAlwaysFull,
            _vm.Performance.PublishMs, _vm.Performance.FrameMs);

        // The probe runs at the size the app is actually compositing at, so its
        // answer is about this document rather than a fixed benchmark canvas.
        var width = (int)Math.Ceiling(_vm.ReportDocWidth * _vm.ReportComposeScale);
        var height = (int)Math.Ceiling(_vm.ReportDocHeight * _vm.ReportComposeScale);

        Canvas.RunWithGpuContext(gpu =>
        {
            var probe = Services.RenderReport.RunUploadProbe(gpu, width, height);
            // Back to the UI thread to write and to report where it went.
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                var path = Services.RenderReport.WriteOnDemand(RenderFacts(), totals, probe);
                _vm.AiStatus = path is null
                    ? "Could not write the render report"
                    : $"Render report written to {path}";
            });
        });
    }

    /// <summary>
    /// Start recording what the pointer delivers, or stop and write the report.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>One command for both halves</b>, because the ritual is one thing an
    /// artist does: arm, hover for a minute doing the thing that misbehaves,
    /// disarm. A pair of menu items would put a decision ("which one do I want
    /// now?") in front of a person who is trying to reproduce a flicker.
    /// </para>
    /// <para>
    /// The status line carries the outcome the way the render report's does. The
    /// live half is <see cref="Services.InputTrace.Armed"/>, which the canvas's
    /// own pen readout folds in — that readout sits where somebody chasing a pen
    /// problem is already looking, and it is the one surface a modal Configure
    /// window could not have been.
    /// </para>
    /// </remarks>
    private void ToggleInputTrace()
    {
        if (!Services.InputTrace.Armed)
        {
            Services.InputTrace.Arm();
            Title = RecordingTitle;
            Announce("Recording pen input — hover, draw and open a flyout, then press the key again to write the report.");
            return;
        }

        var path = Services.InputTrace.WriteReport();
        Title = IdleTitle;
        Announce(path is null
            ? "Could not write the input trace"
            : $"Input trace written to {path}");
    }

    private const string IdleTitle = "Lightbox";

    private const string RecordingTitle = "● Lightbox — recording an input trace (press the key again to stop)";

    /// <summary>
    /// Say something about the trace everywhere it could possibly be read.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Written because the first version said it into a hidden bar.</b> The
    /// status line this used alone lives in the AI strip, which is
    /// <c>IsVisible="{Binding AiEnabled}"</c> — so on a machine with AI
    /// assistance switched off, pressing the key produced no visible change
    /// whatsoever and the feature looked dead. Reported as exactly that, by the
    /// one person who has the tablet this exists for.
    /// </para>
    /// <para>
    /// The <b>window title</b> is the fix that cannot be hidden: nothing else
    /// writes it, every window manager shows it, and it stays legible for the
    /// whole minute the trace is running rather than only at the moment of the
    /// press. The other two are kept because they are where somebody already
    /// looking at a pen problem is looking — the pen readout especially, which
    /// is otherwise only refreshed by a pointer event and so would say nothing
    /// at all until the artist moved the pen.
    /// </para>
    /// </remarks>
    private void Announce(string message)
    {
        _vm.AiStatus = message;
        _vm.PenDiagnostic = message;
    }

    /// <summary>Run a deliberate failure, after asking if there is anything to lose.</summary>
    /// <remarks>
    /// The warning is the scenario's own, not this method's: a survivable failure
    /// interrupts nobody, a crash asks when the drawing has edits worth keeping,
    /// and the hard kill always asks because it takes the process without any of
    /// the usual courtesies. One handler, three policies, decided by the list.
    /// </remarks>
    private async void OnRunCrashScenario(object? sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string key }) return;
        if (Services.CrashScenarios.ByKey(key) is not { } scenario) return;

        var ask = scenario.Warning switch
        {
            Services.CrashWarning.Always => true,
            Services.CrashWarning.WhenUnsaved => _vm.SaveTargetTab?.IsDirty ?? false,
            _ => false,
        };

        if (ask && !await ConfirmAsync(
                "Trigger a test failure",
                $"{scenario.Label} — this ends Lightbox, and unsaved edits in the open drawing "
                    + "will be lost. The autosave recovery copy is not affected.",
                "Crash on purpose"))
        {
            return;
        }

        // Deliberately outside any try/catch. The whole point is that the
        // application's own handlers see this exactly as they would see a real
        // failure; catching it here would test this method instead.
        scenario.Run();
    }

    /// <summary>Put the build on the clipboard, because a bug report needs it.</summary>
    /// <remarks>
    /// "The newest build" is several different programs in a week. The label is
    /// the informational version, which carries the commit.
    /// </remarks>
    private async void OnCopyBuildLabel(object? sender, RoutedEventArgs e)
    {
        if (Clipboard is not { } clipboard) return;
        try
        {
            using var transfer = new DataTransfer();
            transfer.Add(DataTransferItem.Create(DataFormat.Text, _vm.BuildLabel));
            await clipboard.SetDataAsync(transfer);
            _vm.AiStatus = $"Copied: {_vm.BuildLabel}";
        }
        catch (Exception ex)
        {
            Rendering.CanvasControl.LogDiag("copy-build-label", ex);
        }
    }

    private void OnSaveWorkspace(object? sender, RoutedEventArgs e)
    {
        _vm.Workspace.SaveCurrent();
        _vm.AiStatus = $"Saved workspace “{_vm.Workspace.SelectedName}”.";
    }


    // ---- dragging a panel ----------------------------------------------------

    private Docker? _dragging;
    private IPointer? _dragPointer;

    /// <summary>
    /// The window the drag's pointer events arrive in — this one for a docked
    /// panel, the floating window for one being dragged back.
    /// </summary>
    private Window? _dragHost;

    /// <summary>
    /// A header was pulled. From here until the pointer comes up, the window
    /// owns the gesture: it resolves a drop target on every move, shows it, and
    /// commits on release.
    /// </summary>
    /// <remarks>
    /// Pointer capture is taken on the <b>window</b>, not the panel, precisely
    /// because the panel is about to be reparented — capture held by a control
    /// that is being moved between visual trees does not survive the move, and
    /// the drag would end halfway through itself.
    /// </remarks>
    private void BeginPanelDrag(Docker panel, PointerEventArgs e, bool wholeGroup)
    {
        if (_dragging is not null) return;
        _dragging = panel;
        _draggingGroup = wholeGroup;
        // A floating panel lives in its own window, so its pointer events never
        // reach this one. Capture where the panel actually is and translate to
        // main-window coordinates through the screen — that is what makes a
        // torn-out panel dockable again instead of stranded.
        _dragHost = _floating.Values.FirstOrDefault(w => w.PanelId == panel.PanelId) ?? (Window)this;
        _dragPointer = e.Pointer;
        e.Pointer.Capture(_dragHost);
        _dragHost.AddHandler(PointerMovedEvent, OnPanelDragMoved, RoutingStrategies.Tunnel);
        _dragHost.AddHandler(PointerReleasedEvent, OnPanelDragReleased, RoutingStrategies.Tunnel);
        UpdateDropTarget(e);
    }

    private void OnPanelDragMoved(object? sender, PointerEventArgs e)
    {
        if (_dragging is null) return;
        // The button is up and no release reached us — a lost release (the
        // capture target was rebuilt under the pointer) must cancel the drag,
        // not leave a ghost chasing the mouse with no way to put it down.
        if (_dragHost is { } host && !e.GetCurrentPoint(host).Properties.IsLeftButtonPressed)
        {
            DragGhost.Hide();
            EndPanelDrag();
            return;
        }
        UpdateDropTarget(e);
        e.Handled = true;
    }

    private void OnPanelDragReleased(object? sender, PointerReleasedEventArgs e)
    {
        DragGhost.Hide();
        if (_dragging is not { } panel) return;
        var target = ResolveDrop(e);
        // Where the pointer is, in screen space, read before the drag state is
        // torn down — the float fallback below needs it.
        Visual hostVisual = _dragHost ?? this;
        var origin = hostVisual.PointToScreen(e.GetPosition((Visual)(_dragHost ?? this)));
        _draggingGroupAtRelease = _draggingGroup;
        EndPanelDrag();
        e.Handled = true;

        if (_draggingGroupAtRelease)
        {
            // The whole group (Q278). Over nothing it stays where it was: a
            // float holds one panel, so there is nothing for it to become.
            if (target is not { } carried) return;
            if (carried.IntoGroupOf is { } into) _vm.Workspace.JoinGroupWhole(panel.PanelId, into, carried.TabIndex);
            else _vm.Workspace.DockGroup(panel.PanelId, carried.Side, carried.Index);
            return;
        }
        if (target is { } drop)
        {
            // Onto a header: tab into that slot. Onto a body: a slot of its own.
            // Onto a header: tab into that slot, at the position aimed at —
            // which for a tab dropped back in its own header is the whole of
            // the operation, so the group named can be the panel itself.
            if (drop.IntoGroupOf is { } host) _vm.Workspace.JoinGroup(panel.PanelId, host, drop.TabIndex);
            else _vm.Workspace.Dock(panel.PanelId, drop.Side, drop.Index);
            return;
        }
        // Let go over nothing: the panel floats. Dropping a panel into empty
        // space and having it snap back would make tearing one out impossible.
        var info = DockPanels.Of(panel.PanelId);
        _vm.Workspace.Float(
            panel.PanelId, origin.X - 40, origin.Y - 10,
            info.MaxExtent ?? 360, Math.Max(240, info.DefaultExtent));
    }

    /// <summary>
    /// A header's right-click menu: every panel, to open as a tab here, then
    /// the clicked tab's own float and close (Q276).
    /// </summary>
    /// <remarks>
    /// Built fresh on every right-click rather than held, because what it says
    /// — which panels are here, which are elsewhere and where — is the layout
    /// at that moment, and a held menu would have to be kept in step with
    /// every drag.
    /// </remarks>
    internal ContextMenu HeaderMenuFor(Docker panel, DockPanelId subject)
    {
        var target = panel.PanelId;
        var menu = new ContextMenu();
        HeaderMenuPanelState? group = null;
        foreach (var offer in DockHeaderMenu.Panels(_vm.Workspace.Layout, target, IsPanelUsable))
        {
            // A rule between here, elsewhere and closed: the list arrives in
            // those groups, and the rule is what makes them read as groups.
            if (group is { } was && was != offer.State) menu.Items.Add(new Separator());
            group = offer.State;
            var item = new MenuItem
            {
                // Where a panel is now, beside its name, because picking it
                // moves it from there.
                Header = offer.State switch
                {
                    HeaderMenuPanelState.InThisGroup => $"{offer.Title} — here",
                    HeaderMenuPanelState.Elsewhere => $"{offer.Title} — {offer.Where}",
                    _ => offer.Title,
                },
                // The tick means what it means in View ▸ Dockers, open, so one
                // glyph says one thing across the app. Which header it is open
                // in is the suffix's job.
                ToggleType = MenuItemToggleType.CheckBox,
                IsChecked = offer.State != HeaderMenuPanelState.Closed,
            };
            var id = offer.Id;
            item.Click += (_, _) => _vm.Workspace.OpenInGroup(id, target);
            menu.Items.Add(item);
        }
        if (menu.Items.Count > 0) menu.Items.Add(new Separator());

        // The slot's own state, before the tab's verbs: it is about the whole
        // header, which is what was right-clicked.
        if (_vm.Workspace.Layout.CanCollapse(target))
        {
            var collapsed = _vm.Workspace.Layout.IsCollapsed(target);
            var roll = new MenuItem { Header = collapsed ? "Expand group" : "Collapse group" };
            roll.Click += (_, _) => _vm.Workspace.SetCollapsed(target, !collapsed);
            menu.Items.Add(roll);
        }

        var title = DockPanels.TitleOf(subject);
        if (DockPanels.Of(subject).Movable)
        {
            var floating = _vm.Workspace.Layout.SideOf(subject) == DockSide.Floating;
            var flip = new MenuItem { Header = floating ? $"Dock {title} back" : $"Float {title}" };
            flip.Click += (_, _) =>
            {
                if (floating) _vm.Workspace.Redock(subject);
                else FloatFrom(subject, panel);
            };
            menu.Items.Add(flip);
        }
        var close = new MenuItem { Header = $"Close {title}" };
        // The header's own close button says how to get it back; so does this.
        ToolTip.SetTip(close, "Reopen it from this menu or the View menu");
        close.Click += (_, _) => _vm.Workspace.ClosePanel(subject);
        menu.Items.Add(close);
        return menu;
    }


    private void EndPanelDrag()
    {
        if (_dragHost is { } host)
        {
            host.RemoveHandler(PointerMovedEvent, OnPanelDragMoved);
            host.RemoveHandler(PointerReleasedEvent, OnPanelDragReleased);
        }
        _dragPointer?.Capture(null);
        _dragPointer = null;
        _dragHost = null;
        _dragging = null;
        _draggingGroup = false;
        DropIndicator.Show(null);
        DragGhost.Hide();
    }

    /// <summary>
    /// Both halves of the feedback: what is moving, and where it would land.
    /// </summary>
    private void UpdateDropTarget(PointerEventArgs e)
    {
        DropIndicator.Show(ResolveDrop(e));

        // Null when the pointer cannot be mapped into this window — a drag that
        // has wandered off a floating panel onto the desktop. The ghost lives in
        // this window's overlay, so it stops at the edge rather than following.
        if (_dragging is { } panel && PointerOverRoot(e) is { } at)
        {
            // A carried group names every panel in it, so the ghost says what
            // the drop will move.
            DragGhost.Show(
                _draggingGroup
                    ? string.Join(" · ", _vm.Workspace.Layout.SlotOf(panel.PanelId).Select(DockPanels.TitleOf))
                    : DockPanels.TitleOf(panel.PanelId),
                at);
        }
    }

    private DropTarget? ResolveDrop(PointerEventArgs e)
    {
        if (_dragging is not { } panel) return null;
        if (PointerOverRoot(e) is not { } at) return null;
        return ResolveDropAt(at.X, at.Y, panel.PanelId, _draggingGroup);
    }

    /// <summary>What a drop of <paramref name="dragged"/> at a RootGrid point would do.</summary>
    internal DropTarget? ResolveDropAt(double x, double y, DockPanelId dragged, bool wholeGroup = false) =>
        DockZones.Resolve(
            x, y, RectOf(RootGrid), CurrentSlots(), dragged, _vm.Workspace.Layout, wholeGroup, LeftDropEdge());

    /// <summary>Where the left sidebar opens from, in RootGrid coordinates.</summary>
    /// <remarks>
    /// <b>Q291.</b> The tool rail's right edge (rail plus its splitter), not
    /// RootGrid's left edge. The edge bands were measured from RootGrid, whose
    /// left edge is the rail, so an empty left sidebar could only be opened by
    /// dropping on the tools. Only the left edge moves: the top and bottom
    /// strips span the window, rail included. Measured from the rail's columns
    /// rather than from LeftHost, because an empty left host is collapsed and
    /// has no position worth reading.
    /// </remarks>
    internal double LeftDropEdge()
    {
        if (WorkArea.TransformToVisual(RootGrid) is not { } toRoot) return 0;
        var rail = WorkArea.ColumnDefinitions[0].ActualWidth + WorkArea.ColumnDefinitions[1].ActualWidth;
        return Math.Clamp(new Point(rail, 0).Transform(toRoot).X, 0, RootGrid.Bounds.Width);
    }

    /// <summary>
    /// The pointer in RootGrid coordinates, however far away the window it is
    /// actually over happens to be. Null when this window is not on screen.
    /// </summary>
    private Point? PointerOverRoot(PointerEventArgs e)
    {
        if (_dragHost is null || ReferenceEquals(_dragHost, this)) return e.GetPosition(RootGrid);
        Visual host = _dragHost;
        var screen = host.PointToScreen(e.GetPosition(_dragHost));
        Visual root = RootGrid;
        return root.PointToClient(screen);
    }

    /// <summary>Where every docked panel currently is, in RootGrid coordinates.</summary>
    internal List<PanelSlot> CurrentSlots()
    {
        var slots = new List<PanelSlot>();
        var layout = _vm.Workspace.Layout;
        foreach (var (id, panel) in _panels)
        {
            var side = layout.SideOf(id);
            if (side is DockSide.Hidden or DockSide.Floating) continue;
            Visual visual = panel;
            // Effectively visible, not IsVisible. A tab behind another is
            // parked in PanelPool, which is invisible — the docker's own flag
            // stays true, it is still in this window's tree so TransformToVisual
            // answers, and its Bounds are whatever its last arrange left. Taking
            // those as a slot stood a phantom at the pool's origin with the size
            // it last had in a strip: over the tool rail and the left sidebar,
            // where it caught the pointer and drew the highlight where nothing
            // is. And every phantom counted against the four-slot cap, so a lone
            // left docker with four tabs read as a full side and could not be
            // split. The same test DockerUnderPointer has always used.
            if (!panel.IsEffectivelyVisible) continue;
            // The whole transform, not just the origin: a docked panel sits in
            // a scaled region (Q200), so its own width, header and tabs are
            // all in units the window's coordinates are not. Translating only
            // the corner gave drop targets the right place and the wrong size.
            if (visual.TransformToVisual(RootGrid) is not { } toRoot) continue;
            var origin = new Point(0, 0).Transform(toRoot);
            var scaleX = toRoot.M11;
            var scaleY = toRoot.M22;
            slots.Add(new PanelSlot(
                id, side, layout.Place(id).Order,
                new DockRect(origin.X, origin.Y, panel.Bounds.Width * scaleX, panel.Bounds.Height * scaleY),
                // Measured rather than assumed a constant: the header carries a
                // tab strip now, and a band that does not match what is on
                // screen is a drop target you cannot see to aim at.
                panel.HeaderHeight * scaleY,
                // The same measure-don't-assume, one level down: where each tab
                // is, so a drop can name a position in the strip rather than
                // only the group. Lifted from the docker's coordinates into the
                // window's, which is the space every other rectangle here is in.
                [.. panel.TabRects().Select(t => t with
                {
                    Bounds = new DockRect(
                        origin.X + t.Bounds.X * scaleX, origin.Y + t.Bounds.Y * scaleY,
                        t.Bounds.Width * scaleX, t.Bounds.Height * scaleY),
                })]));
        }
        return slots;
    }

    private static DockRect RectOf(Control c) => new(0, 0, c.Bounds.Width, c.Bounds.Height);

    // ---- floating panels -------------------------------------------------------

    /// <summary>
    /// The header's ⧉/⇱ button: float a docked panel from where it stands,
    /// or dock a floating one back where it came from.
    /// </summary>
    private void OnFloatToggle(Docker panel)
    {
        var id = panel.PanelId;
        if (_vm.Workspace.Layout.SideOf(id) == DockSide.Floating)
        {
            _vm.Workspace.Redock(id);
            return;
        }
        FloatFrom(id, panel);
    }

    /// <summary>
    /// Float a panel where <paramref name="shownIn"/> stands, so it appears to
    /// pop out of the strip rather than teleporting somewhere new.
    /// </summary>
    /// <remarks>
    /// The panel and the docker can differ: from the header menu, the tab
    /// floated may be one behind the panel in front, and it pops out of the
    /// slot it was a tab in.
    /// </remarks>
    private void FloatFrom(DockPanelId id, Docker shownIn)
    {
        var at = shownIn.PointToScreen(default);
        var info = DockPanels.Of(id);
        _vm.Workspace.Float(
            id, at.X + 24, at.Y + 24,
            Math.Max(shownIn.Bounds.Width, 260), Math.Max(shownIn.Bounds.Height, Math.Max(240, info.DefaultExtent)));
    }

    private void ShowFloating(DockPanelId id, Docker panel, DockLayout layout)
    {
        if (_floating.TryGetValue(id, out var open))
        {
            open.Activate();
            return;
        }
        // A layout restored at construction — the session, or a workspace
        // saved with a panel torn off — reaches here before this window is
        // visible, and a floating window cannot be shown with a non-visible
        // owner (B289: the app died on the restart after tearing a panel
        // off). Defer the whole re-apply to Opened, when Show(this) is legal;
        // the panel waits in the pool until then.
        if (!IsVisible)
        {
            if (!_floatingDeferred)
            {
                _floatingDeferred = true;
                Opened += (_, _) => ApplyDockLayout();
            }
            return;
        }
        Detach(panel);
        panel.IsFloating = true;
        var window = new FloatingPanelWindow(panel, layout.Place(id));
        window.Dismissed += floated =>
        {
            // The window's own close button closes the panel. Park it first so
            // the panel outlives the window that was showing it.
            if (!_floating.Remove(floated, out var w)) return;
            if (w.Release() is { } released) Park(released);
            _vm.Workspace.SetVisible(floated, false);
        };
        window.Moved += floated =>
        {
            if (!_floating.TryGetValue(floated, out var w)) return;
            var place = _vm.Workspace.Layout.Place(floated);
            place.FloatX = w.Position.X;
            place.FloatY = w.Position.Y;
            (place.FloatWidth, place.FloatHeight) = w.UnscaledSize;
        };
        // A torn-off panel keeps the keyboard it had while docked — see
        // FloatingPanelWindow.Scope for what tearing one off used to cost.
        window.KeyDown += OnKeyDown;
        window.AddHandler(
            KeyUpEvent, OnKeyUpEdge, Avalonia.Interactivity.RoutingStrategies.Tunnel);

        _floating[id] = window;
        window.Show(this);
    }

    /// <summary>The drag in flight carries the whole group (Q278).</summary>
    private bool _draggingGroup;

    /// <summary>
    /// <see cref="_draggingGroup"/>, read before the drag state is torn down,
    /// for the release that is about to apply it.
    /// </summary>
    private bool _draggingGroupAtRelease;

    /// <summary>The panels currently in windows of their own.</summary>
    internal IReadOnlyCollection<FloatingPanelWindow> FloatingWindowsForTests => _floating.Values;

    /// <summary>An Opened re-apply is already queued for a deferred float.</summary>
    private bool _floatingDeferred;

    /// <summary>
    /// Take a panel out of its own window, because the layout no longer says it floats.
    /// </summary>
    /// <remarks>
    /// <b>Only parks what the window still holds, and that is the whole fix for B48.</b>
    /// Two different journeys end here and they need opposite things. Closing the window is
    /// closing the panel, so the panel has to be parked or it goes with the window. But
    /// <em>docking</em> a floating panel reaches here too — and by then
    /// <see cref="ApplyDockLayout"/> has already detached the panel from this window and
    /// put it in a strip, so the window has no content left. Parking unconditionally
    /// therefore did two wrong things at once: it dereferenced a null content, and had it
    /// not thrown it would have pulled the freshly docked panel straight back out of the
    /// strip and into the pool, leaving it in the layout and invisible.
    /// </remarks>
    private void CloseFloating(DockPanelId id)
    {
        if (!_floating.Remove(id, out var window)) return;
        if (window.Release() is { } panel) Park(panel);
        window.Close();
    }

    // Shortcut contexts follow the pointer: the same key can mean different
    // things over the canvas, the timeline, or the Layers docker.

    /// <summary>
    /// Which docker the key press belongs to, or the canvas scope when none.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Derived by walking the tree, not by a flag per docker.</b> The old
    /// form kept a bool for the layers docker and another for the timeline, set
    /// from hand-wired <c>PointerEntered</c> handlers — so a docker could only
    /// own a binding if somebody had added a third bool, and eleven of the twelve
    /// never got one. Asking the element which <see cref="Controls.Docker"/>
    /// contains it works for every docker, including ones that do not exist yet.
    /// </para>
    /// <para>
    /// <b>Hover beats focus, and that is a choice.</b> Focus is sticky and
    /// invisible: leave it in the timeline, move the pointer to the colour
    /// docker, and a focus-first rule would have the same key do two different
    /// things with nothing on screen explaining why. The pointer is where the
    /// artist is looking. Focus is the fallback for the keyboard-only case,
    /// where there is no pointer to consult.
    /// </para>
    /// <para>
    /// <b>The panel is a decision remembered from the last move, confirmed by
    /// the live flags only while the pointer is known present.</b> This took
    /// three implementations to get right, and the two dead ones each name a
    /// state the next change must keep surviving. Caching the <i>element</i>
    /// under the pointer died the moment a docker rebuilt its rows — a detached
    /// visual's parent chain reaches no docker. Asking
    /// <see cref="InputElement.IsPointerOver"/> instead died the moment a pen
    /// left proximity, which it does a centimetre off the tablet, between
    /// pointing at a panel and pressing the key with the other hand — the leave
    /// clears every live flag, and the same event has also been observed
    /// leaving a docker's flag stale-<i>true</i> on X11, so the flag is wrong in
    /// both directions once the pointer is gone. What survives both is an
    /// <i>id</i> resolved at move time, while the element was attached: the next
    /// move overwrites it, and <c>PointerExited</c> deliberately does not — so
    /// lifting the pen over the timeline keeps the timeline, and moving to the
    /// canvas releases it. <see cref="_pointerInWindow"/> gates the live check
    /// for the same reason: <c>IsPointerOver</c> is only evidence while the
    /// pointer is known to be here.
    /// </para>
    /// <para>
    /// <b>A displayed docker's scope is its own id, not its <c>ActiveTab</c>.</b>
    /// Both are the same value whenever the bookkeeping is right — a tab group's
    /// visible control <i>is</i> <c>_panels[active]</c>, because panels live in a
    /// pool and the layout only names them — so this is not a behaviour change
    /// for a healthy layout. It is a change in which of the two is trusted:
    /// <see cref="Controls.Docker.PanelId"/> is the identity of the control the
    /// pointer is physically inside, while <c>ActiveTab</c> is derived state a
    /// strip rebuild writes to. Reading the fact rather than the bookkeeping
    /// costs nothing and removes a way for the scope to be quietly wrong.
    /// </para>
    /// <para>
    /// <b>A key from a torn-off panel is answered by that panel, and the
    /// pointer does not get a say.</b> The hover state below only ever
    /// describes <i>this</i> window — so a floating panel asking it would be
    /// handed wherever the main window's pointer happened to be resting, which
    /// is a different room. The window the key arrived in is the one piece of
    /// evidence that is certainly about the key.
    /// </para>
    /// </remarks>
    /// <param name="from">
    /// The window the key press arrived in — the <c>sender</c> of the key
    /// handler, which is this window for a docked panel and the floating window
    /// for a torn-off one.
    /// </param>
    private Services.ShortcutScope CurrentShortcutScope(object? from = null)
    {
        if (from is FloatingPanelWindow floating) return floating.Scope;
        if (_pointerInWindow && DockerUnderPointer() is { } over)
        {
            return Services.ShortcutScope.In(over.PanelId);
        }
        if (_hoveredPanel is { } remembered) return Services.ShortcutScope.In(remembered);
        if (PanelUnder(FocusManager?.GetFocusedElement() as Visual) is { } focused)
        {
            return Services.ShortcutScope.In(focused);
        }
        return Services.ShortcutScope.Canvas;
    }

    /// <summary>
    /// The docked panel the pointer is inside, asked of the panels themselves.
    /// </summary>
    /// <remarks>
    /// Only ever one: dockers do not overlap, so the first match is the answer.
    /// Parked panels are skipped by the visibility test rather than by knowing
    /// which ones the layout is showing — a pooled docker is in the tree at zero
    /// size and could otherwise claim a pointer that is nowhere near it.
    /// </remarks>
    private Controls.Docker? DockerUnderPointer()
    {
        foreach (var docker in _panels.Values)
        {
            if (docker.IsPointerOver && docker.IsEffectivelyVisible && docker.Bounds.Width > 0)
            {
                return docker;
            }
        }
        return null;
    }

    /// <summary>
    /// The panel of the docker containing this element, if any. Called at
    /// pointer-move time, while the element is guaranteed attached — the id it
    /// returns is what gets remembered, never the element itself.
    /// </summary>
    private static Docking.DockPanelId? PanelUnder(Visual? from)
    {
        for (var v = from; v is not null; v = v.GetVisualParent())
        {
            if (v is Controls.Docker docker) return docker.PanelId;
        }
        return null;
    }

    /// <summary>
    /// The panel the pointer last moved over, or null when that was the canvas
    /// or the chrome. Deliberately survives <c>PointerExited</c>: a pen leaving
    /// proximity is the pointer going away, not the artist pointing somewhere
    /// else, and the key they press next belongs to the place they pointed.
    /// </summary>
    private Docking.DockPanelId? _hoveredPanel;

    /// <summary>
    /// Whether the pointer is known to be in this window — the gate on trusting
    /// the live <c>IsPointerOver</c> flags, which go stale in both directions
    /// once it is not.
    /// </summary>
    private bool _pointerInWindow;

    /// <summary>
    /// The scope a key press would resolve in, for tests.
    /// </summary>
    /// <remarks>
    /// Asserting on the scope directly rather than on what a key happened to do:
    /// inferring it from a side effect is how a probe reports "the shortcut is
    /// dead" when the truth is that inserting a key on a frame that already has
    /// one changes nothing.
    /// </remarks>
    internal Services.ShortcutScope ShortcutScopeForTests => CurrentShortcutScope();

    /// <summary>
    /// Put the resolver in the state a pen leaving proximity produces: the live
    /// pointer flags no longer trusted, the remembered panel intact.
    /// </summary>
    /// <remarks>
    /// The state cannot be reached by moving a headless mouse — a move to
    /// "outside" is still a move, and it would overwrite the memory this exists
    /// to test. Only the platform can take the pointer away without moving it,
    /// and the headless platform never does.
    /// </remarks>
    internal void SimulateProximityLossForTests() => _pointerInWindow = false;

    /// <summary>
    /// Clicking anywhere on a layer-docker row makes that layer active. Ctrl
    /// adds it to the selection (or drops it), Shift takes the run from the
    /// last row picked.
    /// </summary>
    /// <remarks>
    /// Ctrl+click on the row's <em>thumbnail</em> means something else entirely
    /// — select the layer's opaque pixels — and that handler marks the event
    /// handled, so the two never both run. Ctrl/Shift presses on the row's own
    /// buttons are taken earlier, by <see cref="OnLayerListPressedTunnel"/>.
    /// </remarks>
    private void OnLayerRowPressed(object? sender, PointerPressedEventArgs e)
    {
        if ((sender as Control)?.DataContext is not LayerRow row) return;
        if (Services.LayerSelectionTrace.On)
        {
            Services.LayerSelectionTrace.Note(
                $"row press: row {row.SceneIndex}, source {e.Source?.GetType().Name}, mods {e.KeyModifiers}, "
                + $"pointer {e.Pointer.Type}, handled {e.Handled}");
        }
        if (Services.LayerLinkGestures.From(
                e.KeyModifiers, e.GetCurrentPoint(this).Properties.IsRightButtonPressed) is { } gesture)
        {
            // The layer has to be the active one first: every link operation
            // is written in terms of it, and a right-click that linked the
            // PREVIOUSLY active layer would be the worst kind of wrong — it
            // does something, just not to the row under the pointer.
            _vm.SelectLayer(row, toggle: false, range: false);
            ApplyLayerLinkGesture(gesture);
            // Handled, so the row's own context menu does not open on top of
            // a gesture that has already done what it was asked.
            e.Handled = true;
            return;
        }
        // A right-click on a row that is already part of the selection opens its
        // menu on the whole selection, as it does everywhere else; picking the row
        // alone first would throw the rest away before the menu could use it.
        if (e.GetCurrentPoint(this).Properties.IsRightButtonPressed
            && e.KeyModifiers == KeyModifiers.None
            && _vm.SelectedLayerIds.Contains(row.Layer.Id))
        {
            (sender as Control)?.Focus();
            return;
        }
        _vm.SelectLayer(
            row,
            toggle: e.KeyModifiers.HasFlag(KeyModifiers.Control),
            range: e.KeyModifiers.HasFlag(KeyModifiers.Shift));
        // Pull keyboard focus off menus/sliders so the arrow-key layer walk
        // (and Delete/Backspace) reaches the window's shortcut handler.
        (sender as Control)?.Focus();
        ArmLayerDrag(row, e);
    }

    /// <summary>
    /// A press on a folder header picks the folder, and may become a drag of it.
    /// </summary>
    private void OnGroupRowPressed(object? sender, PointerPressedEventArgs e)
    {
        if ((sender as Control)?.DataContext is not GroupRow header) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        _vm.SelectGroup(
            header,
            toggle: e.KeyModifiers.HasFlag(KeyModifiers.Control),
            range: e.KeyModifiers.HasFlag(KeyModifiers.Shift));
        (sender as Control)?.Focus();
        ArmLayerDrag(header, e);
    }

    private void WireLayerListPointer()
    {
        // The layer docker's own drag and its Ctrl/Shift selection clicks.
        // Handled events too: the row's buttons mark their presses and releases
        // handled, and neither the drag nor a modified click may be lost to that.
        LayerList.AddHandler(PointerPressedEvent, OnLayerListPressedTunnel, RoutingStrategies.Tunnel);
        LayerList.AddHandler(PointerMovedEvent, OnLayerListPointerMoved, handledEventsToo: true);
        LayerList.AddHandler(PointerReleasedEvent, OnLayerListPointerReleased, handledEventsToo: true);
        LayerList.AddHandler(PointerCaptureLostEvent, OnLayerListCaptureLost);
        XsheetLayerList.AddHandler(PointerPressedEvent, OnXsheetLayerPressedTunnel, RoutingStrategies.Tunnel);

        // A list scrolled under a still pointer has a different row under it:
        // re-aim the layer drag's drop line without waiting for a move.
        EdgeScroll.Scrolled += () =>
        {
            if (!_layerDragging || _layerDragCandidate is not { } carried) return;
            if (_layerDragScroller is not { } scroller) return;
            // The new offset moves nothing until the next layout, and the line
            // has to be on the row that is under the pointer now — the one the
            // drop will land on — not the one that was there a tick ago.
            scroller.UpdateLayout();
            if (scroller.TranslatePoint(_layerDragInScroller, LayerList) is { } inList)
            {
                AimLayerDrop(carried, inList.Y);
            }
        };
        // Drags the operating system runs — swatches, cels, symbols, project
        // rows — report where they are and nothing else, so whichever list is
        // under the drag is found from the position. Handled events too: the
        // list's own drop handlers mark theirs handled, and this is not a drop.
        AddHandler(DragDrop.DragOverEvent, (_, e) => EdgeScroll.TrackUnder(this, e.GetPosition(this)),
            RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(DragDrop.DragLeaveEvent, (_, _) => EdgeScroll.Stop(),
            RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(DragDrop.DropEvent, (_, _) => EdgeScroll.Stop(),
            RoutingStrategies.Bubble, handledEventsToo: true);

        // Wired from here to keep the constructor inside its line budget; the
        // reveal itself lives with the timeline, in MainWindow.Timeline.cs.
        WireLayerReveal();
    }
    /// <summary>
    /// Ctrl or Shift pressed on an X-sheet layer name is a selection click on the
    /// same selection the layer docker keeps, so the two always agree.
    /// </summary>
    /// <remarks>
    /// Tunnelled and handled: the name is a button whose own click would
    /// activate the layer alone and throw the rest of the selection away. A
    /// plain click is left to that button, as before.
    /// </remarks>
    /// <summary>
    /// Whether keyboard focus is somewhere only a layer can be meant: a row of the
    /// layer docker, or the name of a layer on the X-sheet. A cel on the sheet is
    /// not one, and neither is anywhere else.
    /// </summary>
    private bool LayerSurfaceHasFocus()
    {
        if (TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is not Visual focused) return false;
        if (ReferenceEquals(focused, LayerList) || LayerList.IsVisualAncestorOf(focused)) return true;
        return XsheetLayerList.IsVisualAncestorOf(focused)
            && focused.FindAncestorOfType<Button>(includeSelf: true) is { } button
            && button.Classes.Contains("layerName");
    }

    /// <summary>
    /// The cel last clicked in the X-sheet row that holds keyboard focus, or null —
    /// the cel counterpart of <see cref="LayerSurfaceHasFocus"/>, and the reason
    /// Ctrl+C on a cel is still the cel's (B474).
    /// </summary>
    private FrameCell? FocusedCel()
    {
        if (TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is not Visual focused) return null;
        return (focused as Visual)?.FindAncestorOfType<Controls.XsheetRowView>(includeSelf: true)?.FocusedCell;
    }

    private void OnXsheetLayerPressedTunnel(object? sender, PointerPressedEventArgs e)
    {
        var mods = e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Shift);
        var point = e.GetCurrentPoint(this).Properties;
        if ((e.Source as Visual)?.FindAncestorOfType<Button>(includeSelf: true) is not { } button
            || !button.Classes.Contains("layerName")
            || button.DataContext is not LayerRow row)
        {
            return;
        }

        // A right-click picks the layer it is on unless that layer is already in
        // the selection, in which case the menu that opens covers the lot. Not
        // handled: the menu still has to open.
        if (point.IsRightButtonPressed)
        {
            if (mods == KeyModifiers.None && !_vm.SelectedLayerIds.Contains(row.Layer.Id))
            {
                _vm.SelectLayer(row, toggle: false, range: false);
            }
            (button as Control).Focus();
            return;
        }

        if (mods == KeyModifiers.None || !point.IsLeftButtonPressed) return;
        // B391: handled either way, so the echo cannot reach the button and
        // activate the layer alone either.
        if (!_selectionClickEcho.IsEcho(e.Pointer.Type, row.Layer.Id, mods))
        {
            _vm.SelectLayer(row, toggle: mods.HasFlag(KeyModifiers.Control), range: mods.HasFlag(KeyModifiers.Shift));
        }
        e.Handled = true;
    }

    /// <summary>
    /// One for both lists: a pen tap on the docker is never echoed onto the
    /// X-sheet, and sharing it costs nothing. Settable for a test that needs a
    /// clock it controls.
    /// </summary>
    internal Services.PenClickEcho _selectionClickEcho = new();


    /// <summary>
    /// Ctrl or Shift pressed anywhere on a row is a selection click, whatever
    /// part of the row it landed on.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Why "Ctrl/Shift+click does not always work".</b> Most of a row is
    /// not row: the eye, lock and alpha toggles, the thumbnail, the chips, the
    /// reorder arrows and the eject button take up well over half of it, and
    /// each one took the press for itself — a Ctrl+click on the eye flipped the
    /// eye and left the selection alone. With a pen in a narrow docker, the
    /// share of clicks that landed on one of those was the share that "did not
    /// work".
    /// </para>
    /// <para>
    /// Tunnelled, so it runs before any of them. The one exception is Ctrl on
    /// the thumbnail, which is the documented "select this layer's pixels"
    /// gesture and keeps its meaning.
    /// </para>
    /// </remarks>
    private void OnLayerListPressedTunnel(object? sender, PointerPressedEventArgs e)
    {
        // Every press starts from nothing armed: a drag whose release was lost
        // somewhere must not come back to life on the next press and move.
        if (!_layerDragging)
        {
            _layerDragCandidate = null;
            _layerDragPointer = null;
        }
        var mods = e.KeyModifiers;
        if (Services.LayerSelectionTrace.On)
        {
            var path = new List<string>();
            for (var c = e.Source as Control; c is not null && path.Count < 8; c = c.Parent as Control)
            {
                path.Add(c.Classes.Count > 0 ? $"{c.GetType().Name}.{string.Join(".", c.Classes)}" : c.GetType().Name);
            }
            Services.LayerSelectionTrace.Note(
                $"list press (tunnel): mods {mods}, pointer {e.Pointer.Type}, "
                + $"left {e.GetCurrentPoint(this).Properties.IsLeftButtonPressed}, path {string.Join(" > ", path)}");
        }
        if (!mods.HasFlag(KeyModifiers.Control) && !mods.HasFlag(KeyModifiers.Shift)) return;
        if (mods.HasFlag(KeyModifiers.Alt) || mods.HasFlag(KeyModifiers.Meta)) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;

        Control? row = null;
        var onThumb = false;
        for (var c = e.Source as Control; c is not null; c = c.Parent as Control)
        {
            // A rename in progress keeps its own clicks — Shift+click extends
            // the text selection there. The press lands on the box's inner
            // presenter, so the box is found by walking up, not by Source.
            if (c is TextBox) return;
            if (c.Classes.Contains("layerThumb")) onThumb = true;
            if (c.Classes.Contains("layerRow") || c.Classes.Contains("groupRow"))
            {
                row = c;
                break;
            }
        }
        if (row is null) return;
        if (onThumb && mods.HasFlag(KeyModifiers.Control)) return;

        var selectionMods = mods & (KeyModifiers.Control | KeyModifiers.Shift);
        var targetId = row.DataContext switch
        {
            LayerRow layerRow => layerRow.Layer.Id,
            GroupRow groupRow => groupRow.Group.Id,
            _ => null,
        };
        // B391: a pen tap arriving a second time as Windows Ink's mouse would
        // toggle the row straight back out. Handled, so the row's own buttons
        // do not take the echo instead.
        if (targetId is not null && _selectionClickEcho.IsEcho(e.Pointer.Type, targetId, selectionMods))
        {
            e.Handled = true;
            return;
        }

        switch (row.DataContext)
        {
            case LayerRow layer:
                _vm.SelectLayer(layer, toggle: mods.HasFlag(KeyModifiers.Control), range: mods.HasFlag(KeyModifiers.Shift));
                break;
            case GroupRow header:
                _vm.SelectGroup(header, toggle: mods.HasFlag(KeyModifiers.Control), range: mods.HasFlag(KeyModifiers.Shift));
                break;
            default:
                return;
        }
        row.Focus();
        e.Handled = true;
    }

    // ---- drag a layer row or a folder up or down the stack -------------------

    /// <summary>
    /// How far a pen has to travel before a press is a drag. Wider than the
    /// mouse's, because a pen tip wanders during an ordinary tap and every
    /// wander past the mouse threshold started a drag the artist never meant.
    /// </summary>
    private const double PenDragThresholdPx = 10;

    /// <summary>
    /// Scrolls whichever list a drag is held at the edge of — the layer
    /// docker's own drag, and every drag the operating system runs.
    /// </summary>
    internal Input.DragEdgeScroller EdgeScroll { get; } = new();

    /// <summary>
    /// Where the layer drag last was, in the list's own scroller, for re-aiming
    /// after a scroll.
    /// </summary>
    /// <remarks>
    /// In the scroller's coordinates because the scroller is the one thing
    /// here that stays put: the list moves under the pointer when it scrolls,
    /// and the window is the wrong window altogether once the docker has been
    /// floated out into its own.
    /// </remarks>
    private ScrollViewer? _layerDragScroller;
    private Point _layerDragInScroller;

    private object? _layerDragCandidate;
    private Point _layerDragFrom;
    private IPointer? _layerDragPointer;
    private bool _layerDragging;

    /// <summary>A plain left press may become a drag; a modified one never does.</summary>
    private void ArmLayerDrag(object carried, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || e.KeyModifiers is not KeyModifiers.None)
        {
            return;
        }
        _layerDragCandidate = carried;
        _layerDragFrom = e.GetPosition(LayerList);
        _layerDragPointer = e.Pointer;
    }

    /// <summary>
    /// The layer docker's drag, run inside the list on a captured pointer.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>It used to be an operating-system drag-and-drop</b>
    /// (<c>DoDragDropAsync</c>), which on Windows runs OLE's own modal loop:
    /// every move is a round trip through the shell, the ghost and the line
    /// trail the pointer, and the first moves after the threshold are lost
    /// while the loop starts. A row never leaves this list, so none of that
    /// buys anything. Capturing the pointer on the list keeps every move on
    /// the UI thread's ordinary path, and lets the test suite drive the real
    /// gesture with the headless mouse.
    /// </para>
    /// <para>
    /// Capture goes to the list, not the pressed row, so the drag survives the
    /// row's own control being re-pointed at another layer under it.
    /// </para>
    /// </remarks>
    private void OnLayerListPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_layerDragCandidate is not { } carried || !ReferenceEquals(e.Pointer, _layerDragPointer)) return;
        var point = e.GetCurrentPoint(LayerList);
        // A move with the button up means the release happened somewhere this
        // handler never saw; disarm rather than wait (the cel drag's lesson).
        if (!point.Properties.IsLeftButtonPressed)
        {
            EndLayerDrag();
            return;
        }

        if (!_layerDragging)
        {
            var delta = point.Position - _layerDragFrom;
            var threshold = e.Pointer.Type == PointerType.Mouse
                ? Input.CelDragGesture.ThresholdPx
                : PenDragThresholdPx;
            if (Math.Abs(delta.X) < threshold && Math.Abs(delta.Y) < threshold) return;
            _layerDragging = true;
            e.Pointer.Capture(LayerList);
        }

        _layerDragScroller = Input.DragEdgeScroller.ScrollingAbove(LayerList);
        if (_layerDragScroller is { } scroller)
        {
            _layerDragInScroller = e.GetPosition(scroller);
            EdgeScroll.Track(scroller, _layerDragInScroller);
        }
        else
        {
            EdgeScroll.Stop();
        }
        AimLayerDrop(carried, e.GetPosition(LayerList).Y);
        var name = carried switch { LayerRow r => r.Name, GroupRow g => g.Name, _ => "" };
        DragGhost.Show(name, e.GetPosition(this));
        e.Handled = true;
    }

    private void OnLayerListPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!ReferenceEquals(e.Pointer, _layerDragPointer)) return;
        // A right-click mid-drag is not the end of it; only the left button
        // that picked the row up can put it down.
        if (e.InitialPressMouseButton != MouseButton.Left) return;
        var carried = _layerDragCandidate;
        var dragging = _layerDragging;
        var position = e.GetPosition(LayerList);
        EndLayerDrag();
        if (!dragging || carried is null) return;
        e.Handled = true;

        // Released outside the list is a cancel, the way dropping a dragged
        // file back where it came from is.
        if (position.X < 0 || position.X > LayerList.Bounds.Width) return;
        var (item, hint) = LayerDropUnder(carried, position.Y);
        if (item is not null) _vm.DropOnLayerPanel(carried, item, hint);
    }

    private void OnLayerListCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (_layerDragging) EndLayerDrag();
    }

    /// <summary>Put down whatever the drag was showing, and disarm.</summary>
    private void EndLayerDrag()
    {
        var pointer = _layerDragPointer;
        var wasDragging = _layerDragging;
        _layerDragCandidate = null;
        _layerDragPointer = null;
        _layerDragging = false;
        _layerDragScroller = null;
        EdgeScroll.Stop();
        DragGhost.Hide();
        _vm.ClearLayerDropHints();
        if (wasDragging && pointer?.Captured == LayerList) pointer.Capture(null);
    }

    /// <summary>
    /// The row a drop at this height would land on, and what it would do there.
    /// </summary>
    /// <remarks>
    /// Measured from the realized row containers rather than hit-tested, so the
    /// spacing between rows and the indent in front of folder members belong to
    /// a row instead of to nothing — see <see cref="LayerDropPlan.Locate"/>.
    /// </remarks>
    private (object? Item, LayerDropHint Hint) LayerDropUnder(object carried, double y)
    {
        var items = new List<object>();
        var spans = new List<(double Top, double Bottom)>();
        for (var i = 0; i < _vm.LayerPanelItems.Count; i++)
        {
            if (LayerList.ContainerFromIndex(i) is not { IsVisible: true } container) continue;
            if (container.TranslatePoint(default, LayerList) is not { } top) continue;
            items.Add(_vm.LayerPanelItems[i]);
            spans.Add((top.Y, top.Y + container.Bounds.Height));
        }
        var (index, fraction) = LayerDropPlan.Locate(spans, y);
        if (index < 0) return (null, LayerDropHint.None);
        var item = items[index];
        return (item, _vm.LayerDropHintFor(carried, item, fraction));
    }

    /// <summary>Show the drop line for a drag at this height in the list.</summary>
    private void AimLayerDrop(object carried, double yInList)
    {
        var (item, hint) = LayerDropUnder(carried, yInList);
        _vm.ShowLayerDropHint(hint == LayerDropHint.None ? null : item, hint);
    }

    /// <summary>
    /// Carry out a link gesture on the active layer, or show the menu.
    /// </summary>
    /// <remarks>
    /// The menu is built here rather than in XAML because its contents depend
    /// on state the row does not carry — whether there is a link to leave,
    /// what it already carries, and which bone the Bone tool has selected.
    /// </remarks>
    private void ApplyLayerLinkGesture(Services.LayerLinkGesture gesture)
    {
        switch (gesture)
        {
            case Services.LayerLinkGesture.LinkAbove:
                _vm.LinkLayerAboveCommand.Execute(null);
                break;
            case Services.LayerLinkGesture.LinkBelow:
                _vm.LinkLayerBelowCommand.Execute(null);
                break;
            case Services.LayerLinkGesture.Unlink:
                _vm.UnlinkLayerCommand.Execute(null);
                break;
        }
    }

    /// <summary>
    /// Ctrl+click a layer thumbnail selects the layer's visible pixels
    /// (Shift adds, Alt subtracts); a plain click falls through to the row
    /// and activates the layer.
    /// </summary>
    private void OnLayerThumbPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.KeyModifiers.HasFlag(KeyModifiers.Control)) return;
        if ((sender as Control)?.DataContext is not LayerRow row) return;
        _vm.SelectLayerAlpha(
            row,
            add: e.KeyModifiers.HasFlag(KeyModifiers.Shift),
            subtract: e.KeyModifiers.HasFlag(KeyModifiers.Alt));
        e.Handled = true;
    }
}
