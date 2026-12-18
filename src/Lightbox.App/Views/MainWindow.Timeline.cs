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
public partial class MainWindow
{
    // ---- the chosen layer, shown -------------------------------------------------

    /// <summary>
    /// Choosing a layer brings its row into view in the timeline and the
    /// X-sheet, wherever it was chosen.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The layer docker, the timeline and the sheet are three lists of the
    /// same layers, each scrolling on its own. On a document with more layers
    /// than fit, picking one in the docker used to leave the other two showing
    /// whatever they showed before.
    /// </para>
    /// <para>
    /// <b>Any change of the active layer, not only a click in the docker</b>:
    /// the keyboard's layer up and down and the canvas's own picking want the
    /// same thing, and a choice made in the timeline itself is a row already
    /// showing, for which the smallest scroll is none.
    /// </para>
    /// <para>
    /// <b>Posted rather than done on the spot</b>, because the change arrives
    /// before the rows it names have been laid out — a layer just added has no
    /// container yet — and coalesced, so a burst of changes is one scroll.
    /// </para>
    /// </remarks>
    private void WireLayerReveal()
    {
        _vm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(MainViewModel.ActiveLayerIndex)) QueueLayerReveal();
        };
        // The timeline and the sheet are tabs of one docker: whichever was
        // behind when the layer was chosen catches up when it comes forward.
        // "Comes forward" is asked two ways because a tab is hidden two ways —
        // its docker made invisible, or its content never laid out — and
        // either ends with one of these changing.
        foreach (var docker in new Control[] { XsheetDocker, TimelineDocker })
        {
            docker.PropertyChanged += (_, args) =>
            {
                if (args.Property == IsVisibleProperty && args.NewValue is true) QueueLayerReveal();
            };
        }
        foreach (var list in new Control[] { XsheetLayerList, TimelineTrackView })
        {
            list.PropertyChanged += (_, args) =>
            {
                if (args.Property == BoundsProperty
                    && args.OldValue is Rect { Height: <= 0 } && args.NewValue is Rect { Height: > 0 })
                {
                    QueueLayerReveal();
                }
            };
        }
    }

    private bool _layerRevealQueued;

    private void QueueLayerReveal()
    {
        if (_layerRevealQueued) return;
        _layerRevealQueued = true;
        // The window's own dispatcher, not the ambient one (B93).
        Dispatcher.Post(
            () =>
            {
                _layerRevealQueued = false;
                RevealActiveLayer();
            },
            Avalonia.Threading.DispatcherPriority.Loaded);
    }

    private void RevealActiveLayer()
    {
        var index = ActiveLayerRowIndex(_vm);
        if (index < 0) return;

        if (XsheetLayerList.ContainerFromIndex(index) is { } sheetRow)
        {
            // The ruler pinned over the sheet's top would otherwise cover the row.
            RevealVertically(sheetRow, 0, sheetRow.Bounds.Height, band: Ruler.Bounds.Height);
        }
        var row = TimelineRowOfActiveLayer(_vm);
        RevealVertically(TimelineTrackView, TrackView.RulerHeight + row * TrackView.RowPitch, TrackView.RowPitch,
            band: TrackView.RulerHeight);
    }

    /// <summary>The active layer's place in <see cref="MainViewModel.SheetRows"/>, or -1 when its folder is folded there.</summary>
    private static int ActiveLayerRowIndex(MainViewModel vm)
    {
        var layers = vm.Doc.Scene.Layers;
        if (vm.ActiveLayerIndex < 0 || vm.ActiveLayerIndex >= layers.Count) return -1;
        var active = layers[vm.ActiveLayerIndex];
        for (var i = 0; i < vm.SheetRows.Count; i++)
        {
            if (vm.SheetRows[i] is LayerRow row && ReferenceEquals(row.Layer, active)) return i;
        }
        return -1;
    }

    /// <summary>
    /// The timeline row the active layer is drawn on, or -1.
    /// </summary>
    /// <remarks>
    /// The timeline's first rows are not layers — the camera, then the
    /// armature and its bones — and the layers follow in the order of
    /// <see cref="MainViewModel.SheetRows"/>. How many come first is
    /// <see cref="MainViewModel.TracksAboveLayers"/>, the one place that
    /// counts them; a second count here would be free to disagree with it.
    /// </remarks>
    internal static int TimelineRowOfActiveLayer(MainViewModel vm) =>
        ActiveLayerRowIndex(vm) is var index and >= 0 ? vm.TracksAboveLayers + index : -1;

    /// <summary>
    /// Scroll every list above <paramref name="control"/> just far enough to
    /// show the span from <paramref name="y"/> down <paramref name="height"/> of it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Every scroller, not the nearest.</b> The sheet has a scroller of its
    /// own inside the docker's, and the docker's gives it all the height it
    /// asks for — so the inner one never scrolls vertically and the outer one
    /// is the one that has to move. Which of them scrolls is a fact about the
    /// layout, so each is asked.
    /// </para>
    /// <para>
    /// Vertical only. The sheet scrolls along the frames as well, and finding
    /// a layer must not cost the artist their place in time.
    /// </para>
    /// <para>
    /// <b>What an inner list was just scrolled by is carried outward.</b> A
    /// new offset does not move anything until the next layout, so the row's
    /// position in an outer list is still the old one; it is corrected by the
    /// amount already scrolled rather than read back stale.
    /// </para>
    /// </remarks>
    /// <param name="band">
    /// The height of a ruler pinned over the top of the view, which covers
    /// whatever is scrolled to sit beneath it. The span is revealed with that
    /// much room above it, so it lands below the band rather than under it.
    /// </param>
    internal static void RevealVertically(Control control, double y, double height, double band = 0)
    {
        if (!control.IsEffectivelyVisible || height <= 0) return;
        var alreadyScrolled = 0.0;
        foreach (var scroller in control.GetVisualAncestors().OfType<ScrollViewer>())
        {
            if (scroller.VerticalScrollBarVisibility == ScrollBarVisibility.Disabled) continue;
            if (control.TranslatePoint(new Point(0, y), scroller) is not { } inView) continue;

            var offset = scroller.Offset.Y;
            var top = inView.Y - alreadyScrolled + offset - band;
            var furthest = Math.Max(0, scroller.Extent.Height - scroller.Viewport.Height);
            var target = Math.Clamp(
                Input.ScrollReveal.Offset(offset, scroller.Viewport.Height, top, top + band + height), 0, furthest);
            if (Math.Abs(target - offset) <= 0.5) continue;
            scroller.Offset = scroller.Offset.WithY(target);
            alreadyScrolled += target - offset;
        }
    }


    // ---- the X-sheet's ruler stays in view ---------------------------------------

    /// <summary>
    /// Keep the X-sheet's frame ruler at the top of what is visible when the
    /// sheet is scrolled down a long layer list.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A translate rather than moving the ruler out of the scroller: the ruler
    /// and the rows share one horizontal scroll, and a ruler outside it would
    /// need that scroll kept in step by hand. Raised above the rows so it
    /// covers them rather than being covered; its own background is opaque.
    /// </para>
    /// <para>
    /// The panel's viewport rather than a particular scroller's offset: it
    /// says how much of the sheet is scrolled away whichever ancestor is doing
    /// the scrolling, which in a docker is not always the nearest one. Read
    /// off the panel, not the ruler, because the ruler's own position moves
    /// with the translate (see TranslatePoint through a render transform).
    /// </para>
    /// </remarks>
    private void OnXsheetViewportChanged(object? sender, Avalonia.Layout.EffectiveViewportChangedEventArgs e)
    {
        if (sender is not Control panel) return;
        var viewport = e.EffectiveViewport;
        var top = viewport.Width <= 0 || viewport.Height <= 0
            ? 0
            : TrackView.StickyTop(viewport.Y, panel.Bounds.Height, Ruler.Bounds.Height);
        Ruler.ZIndex = 1;
        if (Ruler.RenderTransform is Avalonia.Media.TranslateTransform shift && shift.Y == top) return;
        Ruler.RenderTransform = top == 0 ? null : new Avalonia.Media.TranslateTransform(0, top);
    }

    // ---- timeline cell context menu -----------------------------------------

    private static FrameCell? CellOf(object? sender) => (sender as Control)?.DataContext as FrameCell;

    private void OnInsertKeyframe(object? sender, RoutedEventArgs e)
    {
        if (CellOf(sender) is { } cell) _vm.InsertFrameAt(cell, FrameRole.Key);
    }

    private void OnInsertBreakdown(object? sender, RoutedEventArgs e)
    {
        if (CellOf(sender) is { } cell) _vm.InsertFrameAt(cell, FrameRole.Breakdown);
    }

    private void OnInsertInbetweenFrame(object? sender, RoutedEventArgs e)
    {
        if (CellOf(sender) is { } cell) _vm.InsertFrameAt(cell, FrameRole.Inbetween);
    }

    private void OnMarkAsKey(object? sender, RoutedEventArgs e)
    {
        if (CellOf(sender) is { } cell) _vm.MarkCelAs(cell, FrameRole.Key);
    }

    private void OnMarkAsBreakdown(object? sender, RoutedEventArgs e)
    {
        if (CellOf(sender) is { } cell) _vm.MarkCelAs(cell, FrameRole.Breakdown);
    }

    private void OnMarkAsInbetween(object? sender, RoutedEventArgs e)
    {
        if (CellOf(sender) is { } cell) _vm.MarkCelAs(cell, FrameRole.Inbetween);
    }

    /// <summary>
    /// The X-sheet's way into the bone system's one timeline command. Aimed at
    /// the cel that was right-clicked, not at the playhead — see
    /// <c>MainViewModel.InsertDrawingFromPoseAt</c>.
    /// </summary>
    private void OnInsertDrawingFromPose(object? sender, RoutedEventArgs e)
    {
        if (CellOf(sender) is { } cell) _vm.InsertDrawingFromPoseAt(cell);
    }

    private void OnSetStartFrame(object? sender, RoutedEventArgs e)
    {
        if (CellOf(sender) is { } cell) _vm.SetPlaybackStart(cell);
    }

    private void OnSetEndFrame(object? sender, RoutedEventArgs e)
    {
        if (CellOf(sender) is { } cell) _vm.SetPlaybackEnd(cell);
    }

    private void OnClearPlaybackRange(object? sender, RoutedEventArgs e) => _vm.ClearPlaybackRange();

    // ---- exposure editing + cel clipboard (context menu) ----------------------

    private void OnExtendExposure(object? sender, RoutedEventArgs e)
    {
        if (CellOf(sender) is { } cell) _vm.ExtendExposureAt(cell);
    }

    private void OnReduceExposure(object? sender, RoutedEventArgs e)
    {
        if (CellOf(sender) is { } cell) _vm.ReduceExposureAt(cell);
    }

    private void OnRetimeCel(object? sender, RoutedEventArgs e)
    {
        if (CellOf(sender) is { } cell) _vm.ApplyTimingAt(cell);
    }

    /// <summary>
    /// The timing chart editor (Q58), as a small window over the cel: the
    /// ladder from this extreme to the next key, preset shapes to start
    /// from, and a clear that returns the extreme to the bar's default.
    /// Edits write through the view model, so each is one undo step.
    /// </summary>
    private void OnEditTimingChart(object? sender, RoutedEventArgs e)
    {
        if (CellOf(sender) is not { } cell) return;
        var anchor = _vm.ChartAnchorFrame(cell);
        if (anchor < 0)
        {
            _vm.AiStatus = "A timing chart needs a key drawing to sit on.";
            return;
        }

        var dialog = new Window
        {
            Title = $"Timing chart on frame {anchor + 1}",
            Width = 300,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };

        var ladder = new Controls.TimingChartView { Rungs = _vm.ChartAt(cell) };

        // Whether the chart is live, derived from the record on every edit —
        // a stale chart is ignored by the spacing curve, and that has to be
        // readable here rather than discovered by counting drawings.
        var state = new TextBlock { FontSize = 11, Opacity = 0.7, TextWrapping = Avalonia.Media.TextWrapping.Wrap };
        void RefreshState()
        {
            var rungs = _vm.ChartAt(cell)?.Count ?? 0;
            var run = _vm.ChartRunInbetweens(cell);
            state.Text = rungs == 0
                ? "No chart — the bar's count and easing decide."
                : run is not { } drawings || drawings == 0
                    ? $"{rungs} rung{(rungs == 1 ? "" : "s")}: ＋ Inbetween draws one drawing per rung."
                    : rungs == drawings
                        ? $"{rungs} rung{(rungs == 1 ? "" : "s")}, matching the run — the spacing curve reads this chart."
                        : $"{rungs} rung{(rungs == 1 ? "" : "s")} but the run holds {drawings} drawing{(drawings == 1 ? "" : "s")} — the spacing curve keeps the easing until they agree.";
        }
        RefreshState();

        ladder.ChartEdited += chart =>
        {
            _vm.SetChartAt(cell, chart);
            ladder.Rungs = _vm.ChartAt(cell);
            RefreshState();
        };

        var hint = new TextBlock
        {
            Text = "Each rung is one inbetween. Drag to re-space, click to add, right-click to remove.",
            FontSize = 11,
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            Opacity = 0.7,
        };

        // Preset shapes seed the ladder with today's rung count (3 when
        // empty), so "Ease in" answers with the chart it names rather than
        // asking for a count first.
        var presets = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 4 };
        foreach (var (label, easing) in (ValueTuple<string, Lightbox.Core.Inbetween.Easing>[])
                 [("Even", Lightbox.Core.Inbetween.Easing.Linear),
                  ("Ease in", Lightbox.Core.Inbetween.Easing.EaseIn),
                  ("Ease out", Lightbox.Core.Inbetween.Easing.EaseOut),
                  ("Ease in-out", Lightbox.Core.Inbetween.Easing.EaseInOut)])
        {
            var choice = easing;
            var button = new Button { Content = label, FontSize = 11, Padding = new Thickness(6, 2) };
            button.Click += (_, _) =>
            {
                // Seeded with the run's own drawing count when there is one,
                // so the preset lands live rather than pre-stale.
                var count = _vm.ChartAt(cell)?.Count
                    ?? (_vm.ChartRunInbetweens(cell) is { } run and > 0 ? run : 3);
                _vm.SetChartAt(cell, Lightbox.Core.Inbetween.TimingChart.FromEasing(count, choice));
                ladder.Rungs = _vm.ChartAt(cell);
                RefreshState();
            };
            presets.Children.Add(button);
        }

        var clear = new Button { Content = "Clear chart", FontSize = 11, Padding = new Thickness(6, 2) };
        clear.Click += (_, _) =>
        {
            _vm.SetChartAt(cell, null);
            ladder.Rungs = null;
            RefreshState();
        };

        dialog.Content = new StackPanel
        {
            Margin = new Thickness(12),
            Spacing = 8,
            Children = { ladder, state, presets, clear, hint },
        };
        dialog.Show(this);
    }

    private void OnSaveTimingPreset(object? sender, RoutedEventArgs e) => _vm.SaveTimingPreset();

    private void OnDeleteTimingPreset(object? sender, RoutedEventArgs e) => _vm.DeleteSelectedTimingPreset();

    private void OnClearCel(object? sender, RoutedEventArgs e)
    {
        if (CellOf(sender) is { } cell) _vm.ClearCelAt(cell);
    }

    private void OnDeleteCel(object? sender, RoutedEventArgs e)
    {
        if (CellOf(sender) is { } cell) _vm.DeleteCelAt(cell);
    }

    private void OnInsertBlankFrame(object? sender, RoutedEventArgs e)
    {
        if (CellOf(sender) is { } cell) _vm.InsertBlankFrameAt(cell);
    }

    private void OnCopyCel(object? sender, RoutedEventArgs e)
    {
        if (CellOf(sender) is { } cell) _vm.CopyCel(cell);
    }

    private void OnCutCel(object? sender, RoutedEventArgs e)
    {
        if (CellOf(sender) is { } cell) _vm.CutCel(cell);
    }

    private void OnPasteCel(object? sender, RoutedEventArgs e)
    {
        if (CellOf(sender) is { } cell) _vm.PasteCel(cell);
    }

    // ---- Animation menu ---------------------------------------------------------
    // The cel context menu's verbs, re-aimed: a menu item has no cel under a
    // pointer, so each acts on the active layer's cel at the playhead — the
    // same answer the timeline shortcuts give.

    private void OnMenuInsertKeyframe(object? sender, RoutedEventArgs e) =>
        _vm.InsertFrameAtPlayhead(FrameRole.Key);

    private void OnMenuInsertBreakdown(object? sender, RoutedEventArgs e) =>
        _vm.InsertFrameAtPlayhead(FrameRole.Breakdown);

    private void OnMenuInsertInbetween(object? sender, RoutedEventArgs e) =>
        _vm.InsertFrameAtPlayhead(FrameRole.Inbetween);

    private void OnMenuMarkAsKey(object? sender, RoutedEventArgs e) => _vm.MarkCelAtPlayheadAs(FrameRole.Key);

    private void OnMenuMarkAsBreakdown(object? sender, RoutedEventArgs e) => _vm.MarkCelAtPlayheadAs(FrameRole.Breakdown);

    private void OnMenuMarkAsInbetween(object? sender, RoutedEventArgs e) => _vm.MarkCelAtPlayheadAs(FrameRole.Inbetween);

    private void OnMenuExtendExposure(object? sender, RoutedEventArgs e) => _vm.ExtendExposureAtPlayhead();

    private void OnMenuReduceExposure(object? sender, RoutedEventArgs e) => _vm.ReduceExposureAtPlayhead();

    private void OnMenuCopyCel(object? sender, RoutedEventArgs e) => _vm.CopyCurrentCel();

    private void OnMenuCutCel(object? sender, RoutedEventArgs e) => _vm.CutCurrentCel();

    private void OnMenuPasteCel(object? sender, RoutedEventArgs e) => _vm.PasteCurrentCel();

    private void OnMenuClearCel(object? sender, RoutedEventArgs e) => _vm.ClearCelAtPlayhead();

    private void OnMenuDeleteCel(object? sender, RoutedEventArgs e) => _vm.DeleteCelAtPlayhead();

    private void OnMenuInsertBlankFrame(object? sender, RoutedEventArgs e) => _vm.InsertBlankFrameAtPlayhead();

    private void OnMenuInsertBlankKeyframe(object? sender, RoutedEventArgs e) => _vm.InsertBlankKeyframeAtPlayhead();

    private void OnInsertBlankKeyframe(object? sender, RoutedEventArgs e)
    {
        if (CellOf(sender) is { } cell) _vm.InsertBlankKeyframeAt(cell);
    }

    private void OnMenuSetStartFrame(object? sender, RoutedEventArgs e) => _vm.SetPlaybackStartAtPlayhead();

    private void OnMenuSetEndFrame(object? sender, RoutedEventArgs e) => _vm.SetPlaybackEndAtPlayhead();

    // ---- multi-cel selection (Ctrl+click, Shift+click, drag) --------------------

    /// <summary>A drag from an empty cel selects a block (Q207); a drag from a drawing moves it.</summary>
    private readonly Input.CelBlockSelectGesture _celSelect = new();

    /// <summary>The cel under the pointer, read off the drawn row it is over (Q282).</summary>
    private static FrameCell? CellUnder(PointerEventArgs e) =>
        (e.Source as Visual)?.FindAncestorOfType<XsheetRowView>(includeSelf: true) is { } row
            ? row.CellAt(e.GetPosition(row))
            : null;

    private void OnTimelinePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (CellUnder(e) is not { } cell) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        // Both are handled here and marked handled, so the cell's own click —
        // which selects the frame and clears the selection — never also runs.
        if (e.KeyModifiers.HasFlag(KeyModifiers.Shift))
        {
            _vm.RangeSelectTo(cell);
            e.Handled = true;
            return;
        }
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            _vm.ToggleCelSelection(cell);
            e.Handled = true;
            return;
        }
        // A second click on the same cel: go there AND draw there (Q224). The
        // first click of the pair has already picked the cel through the
        // button's own command; this one switches the layer, and is marked
        // handled so the command does not then pick it back.
        if (e.ClickCount == 2 && e.KeyModifiers == KeyModifiers.None)
        {
            _celDrag.Cancel();
            _celDragPress = null;
            _celSelect.Cancel();
            _vm.ActivateCel(cell);
            e.Handled = true;
            return;
        }
        // Remember the press so a later move can turn it into a drag. Which
        // drag is CelPressRouting's call, and it arms exactly one of the two,
        // so they cannot both claim the press.
        var press = Input.CelPressRouting.For(cell, e.KeyModifiers.HasFlag(KeyModifiers.Alt));
        _celDrag.Press(cell, e.GetPosition(this), leftButton: true, keyed: press == Input.CelPress.Move);
        _celDragPress = _celDrag.Candidate is null ? null : e;
        if (press == Input.CelPress.Select) _celSelect.Press(cell, e.GetPosition(this), leftButton: true);
        else _celSelect.Cancel();
    }

    /// <summary>
    /// A context menu and a cel drag are two readings of the same press, and
    /// only one can win.
    /// </summary>
    /// <remarks>
    /// B8: a pen right-click is a press-and-hold, so the press armed the drag
    /// and the hold opened the menu — then moving towards "Insert frame"
    /// crossed the threshold, started a drag, and the drag seized the pointer
    /// and shut the menu. A mouse right-click never arms it, which is why the
    /// report said a mouse was fine.
    /// </remarks>
    private void OnTimelineContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        _celDrag.Cancel();
        _celDragPress = null;
        _celSelect.Cancel();
    }

    /// <summary>
    /// Letting go ends the gesture, whether or not a move ever arrived.
    /// </summary>
    /// <remarks>
    /// The arming press used to be cleared only by a move that found the
    /// button up, so lifting the pen without moving left it armed — and the
    /// next press-and-drag anywhere on that cel would pick up a gesture that
    /// began minutes earlier.
    /// </remarks>
    private void OnTimelinePointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        DropCel(e);
        _celDrag.Cancel();
        _celDragPress = null;
        _celSelect.Cancel();
    }

    // ---- drag a cel along its row ------------------------------------------------
    //
    // B477: on a captured pointer, not an operating-system drag-and-drop. It
    // was DoDragDropAsync, which on Windows runs OLE's own modal loop, and
    // that loop decides whether the drag goes on by asking whether a mouse
    // button is down. A pen's press is a pointer message, not a mouse button,
    // so OLE dropped the cel on its first poll, back where it started — "works
    // with mouse, not with pen". The layer docker left OLE for the same family
    // of reasons (MainWindow.Workspace.cs, OnLayerListPointerMoved). The press
    // already captured the pointer on the cel's button, so every move keeps
    // arriving at OnCellPointerMoved and the release at the window's tunnel.

    /// <summary>The cel being carried, and the pointer carrying it.</summary>
    private (FrameCell Source, IPointer Pointer)? _celCarry;

    /// <summary>The cel under a point in the window, whatever has the pointer captured.</summary>
    private FrameCell? CelAt(Point inWindow) =>
        this.GetVisualsAt(inWindow).OfType<XsheetRowView>()
            .Select(row => this.TranslatePoint(inWindow, row) is { } at ? row.CellAt(at) : null)
            .FirstOrDefault(c => c is not null);

    private void TrackCelDrag(PointerEventArgs e)
    {
        var at = e.GetPosition(this);
        EdgeScroll.TrackUnder(this, at);
        if (_celCarry is { } carry) DragGhost.Show($"Frame {carry.Source.Index + 1}", at);
        e.Handled = true;
    }

    private void EndCelDrag()
    {
        _celCarry = null;
        _celDrag.Finished();
        _celDragPress = null;
        EdgeScroll.Stop();
        DragGhost.Hide();
    }

    /// <summary>Put a carried cel down on the cel under the pointer, along its own row.</summary>
    private void DropCel(PointerReleasedEventArgs e)
    {
        if (_celCarry is not { } carry || !ReferenceEquals(e.Pointer, carry.Pointer)) return;
        var target = CelAt(e.GetPosition(this));
        var copy = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        EndCelDrag();
        if (target is null || ReferenceEquals(target, carry.Source)) return;
        // Another row is refused by MoveCel, with a status line saying so.
        _vm.MoveCel(carry.Source, target, copy);
    }


    private void OnCellPointerMoved(object? sender, PointerEventArgs e)
    {
        if (sender is not XsheetRowView row) return;
        // Null when the row holding the pointer is not the one under it — a
        // carry or a block on its way to another row.
        var cell = row.CellAt(e.GetPosition(row));
        if (_celCarry is { } carrying)
        {
            if (!ReferenceEquals(e.Pointer, carrying.Pointer)) return;
            // The button came up somewhere this never heard about: put it back.
            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) EndCelDrag();
            else TrackCelDrag(e);
            return;
        }
        if (_celSelect.From is { } from)
        {
            var at = e.GetCurrentPoint(this);
            if (_celSelect.Moved(at.Position, at.Properties.IsLeftButtonPressed, out var started))
            {
                // The pressed row holds the pointer, so every move would report
                // it. Letting go of the capture sends moves to whichever row is
                // under the pointer — and means the release is no longer a click
                // on the first cel, which would move the playhead and clear the
                // block just made.
                if (started) e.Pointer.Capture(null);
                if (cell is not null && _celSelect.CornerMovedTo(cell)) _vm.DragSelectTo(from, cell);
            }
            return;
        }
        if (_celDragPress is null) return;
        // The press holds the pointer on its row, as the button held it on its
        // cel: what is being dragged is the cel pressed, wherever the pointer
        // has got to since.
        if (_celDrag.Candidate is not { } pressed)
        {
            _celDragPress = null;
            return;
        }
        var point = e.GetCurrentPoint(this);
        if (!_celDrag.ShouldStart(pressed, point.Position, point.Properties.IsLeftButtonPressed,
                Input.CelDragGesture.ThresholdFor(e.Pointer.Type)))
        {
            if (_celDrag.Candidate is null) _celDragPress = null;
            return;
        }
        _celCarry = (pressed, e.Pointer);
        e.Pointer.Capture(row); // already the press's; said so the drag owns it
        TrackCelDrag(e);
    }

    // ---- frame markers -------------------------------------------------------------

    private async void OnEditMarker(object? sender, RoutedEventArgs e)
    {
        if (CellOf(sender) is not { } cell) return;
        var existing = _vm.MarkerAt(cell.Index);

        var dialog = new Window
        {
            Title = $"Marker on frame {cell.Index + 1}",
            Width = 340,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        var labelBox = new TextBox { Text = existing?.Label ?? "", PlaceholderText = "Label (e.g. “walk starts”)" };
        Controls.NameEntry.SetSelectOnShow(labelBox, true);
        var chosenColor = existing?.Color ?? "#e0a030";
        var swatches = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 6 };
        foreach (var hex in new[] { "#e0a030", "#e05555", "#4caf50", "#4a6ea9", "#b05ac9", "#20b2aa" })
        {
            // Plain buttons with a white ring on the chosen one — a checked
            // ToggleButton's theme background would hide the swatch color.
            var swatch = new Button
            {
                Width = 30,
                Height = 24,
                Background = new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse(hex)),
                BorderThickness = new Avalonia.Thickness(2),
                BorderBrush = hex == chosenColor ? Avalonia.Media.Brushes.White : Avalonia.Media.Brushes.Transparent,
            };
            swatch.Click += (_, _) =>
            {
                chosenColor = hex;
                foreach (var other in swatches.Children.OfType<Button>())
                {
                    other.BorderBrush = Avalonia.Media.Brushes.Transparent;
                }
                swatch.BorderBrush = Avalonia.Media.Brushes.White;
            };
            swatches.Children.Add(swatch);
        }
        var ok = new Button { Content = "Save marker", MinWidth = 110, IsDefault = true };
        var cancel = new Button { Content = "Cancel", MinWidth = 80, IsCancel = true };
        var save = false;
        ok.Click += (_, _) => { save = true; dialog.Close(); };
        cancel.Click += (_, _) => dialog.Close();
        dialog.Content = new StackPanel
        {
            Margin = new Avalonia.Thickness(14),
            Spacing = 10,
            Children =
            {
                labelBox,
                swatches,
                new StackPanel
                {
                    Orientation = Avalonia.Layout.Orientation.Horizontal,
                    Spacing = 8,
                    HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
                    Children = { ok, cancel },
                },
            },
        };
        await dialog.ShowDialog(this);
        if (save) _vm.SetMarkerAt(cell.Index, labelBox.Text ?? "", chosenColor);
    }

    private void OnRemoveMarker(object? sender, RoutedEventArgs e)
    {
        if (CellOf(sender) is { } cell) _vm.RemoveMarkerAt(cell.Index);
    }
}
