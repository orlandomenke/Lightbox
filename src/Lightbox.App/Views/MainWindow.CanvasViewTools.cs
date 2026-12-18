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
    // ---- canvas view tools (view-only: never touch the document) -------------

    private void OnZoomIn(object? sender, RoutedEventArgs e) => Canvas.ZoomIn();

    private void OnZoomOut(object? sender, RoutedEventArgs e) => Canvas.ZoomOut();

    private void OnRotateCw(object? sender, RoutedEventArgs e) => Canvas.RotateBy(15);

    private void OnRotateCcw(object? sender, RoutedEventArgs e) => Canvas.RotateBy(-15);

    private void OnToggleMirror(object? sender, RoutedEventArgs e) => Canvas.ToggleMirror();

    private void OnResetView(object? sender, RoutedEventArgs e) => Canvas.ResetView();


    /// <summary>
    /// The release edge, so a borrowed tool comes back.
    /// </summary>
    /// <remarks>
    /// Tunnelling where it is attached, because a focused control that swallows
    /// the key-up would otherwise leave the modifier stuck down and the artist
    /// holding an eyedropper they let go of — the failure mode that makes a
    /// momentary tool worse than none. A named method rather than a lambda
    /// because every floating panel window attaches it too: a hold that begins
    /// in the main window and ends in a torn-off panel has to release, and the
    /// two copies this would otherwise need are two chances to fix one of them.
    /// </remarks>
    private void OnKeyUpEdge(object? sender, KeyEventArgs e)
    {
        _vm.ApplyHeldModifiers(e.KeyModifiers);
        // The other half of a momentary tool key (B176): matched on the
        // physical key rather than the gesture, so a modifier pressed
        // mid-hold cannot orphan the release.
        if (_momentaryToolKey is { } held && e.Key == held.Key)
        {
            _momentaryToolKey = null;
            _vm.EndMomentaryTool(held.Tool);
        }
    }

    /// <summary>
    /// Characters going into type being set on the canvas.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Text input rather than key presses, and the difference is the whole
    /// reason this exists.</b> A <c>KeyDown</c> is a physical key; what a person
    /// typed is a string that depends on their layout, their dead keys and their
    /// input method — so an accented character, a Greek letter or anything
    /// composed comes through here and could not be reconstructed from key codes
    /// without reimplementing the platform.
    /// </para>
    /// <para>
    /// Tunnelled so it is seen before a focused control eats it, and it does
    /// nothing at all unless the text tool is mid-session — a text box being
    /// typed into is still the ordinary case for this event.
    /// </para>
    /// </remarks>
    /// <summary>
    /// Point the canvas's per-tool gestures at the view model.
    /// </summary>
    /// <remarks>
    /// Here rather than in the constructor because <c>MainWindow.axaml.cs</c> is
    /// on the monolith ratchet and this is exactly what a partial is for: one
    /// list of what the canvas hands to which tool, next to the handlers that
    /// receive it.
    /// </remarks>
    private void WireCanvasTools()
    {
        Canvas.PickClicked += _vm.PickColorAt;
        Canvas.LayerPickClicked += OnLayerPickClicked;
        Canvas.GradientDragStarted += _vm.BeginGradient;
        Canvas.GradientDragMoved += _vm.MoveGradient;
        Canvas.GradientDragEnded += _vm.EndGradient;
        Canvas.GradientDragCancelled += _vm.CancelGradient;
        _vm.GradientAxisChanged += Canvas.SetGradientAxis;
        Canvas.ShapeDragStarted += _vm.BeginShape;
        Canvas.ShapeDragMoved += _vm.MoveShape;
        Canvas.ShapeDragEnded += _vm.EndShape;
        Canvas.TextPlaced += _vm.BeginText;
        // A press starts a caret; the sweep after it carries the far end of a
        // selection, and a double-click takes the word. All three land on the
        // same block, because BeginText picks up whatever the press was over.
        Canvas.TextDragged += _vm.DragTextSelectionTo;
        Canvas.TextWordPicked += OnTextWordPicked;
        // The Arrow's double-click, beside the one that opens a line for node
        // editing — same gesture, same reasoning.
        Canvas.SetEnterTextEdit(_vm.EnterTypeAt);

        // Typed characters, which are not the same thing as keys: a keyboard
        // layout, a dead key and an input method all resolve here and nowhere
        // else. Tunnelled so the canvas sees them before a focused control eats
        // them; only the text tool listens.
        AddHandler(
            TextInputEvent, OnCanvasTextInput, Avalonia.Interactivity.RoutingStrategies.Tunnel);
    }

    /// <summary>
    /// A double-click with the text tool: open the block if it is not already
    /// open, then take the word under the pointer.
    /// </summary>
    /// <remarks>
    /// Both halves, because the first click of a double-click has already been
    /// delivered as a press — so the session is usually up by now, and the only
    /// case that is not is a double-click that arrives without its first press
    /// reaching us. Asking again costs a hit test and removes the case.
    /// </remarks>
    private void OnTextWordPicked(double x, double y)
    {
        if (!_vm.TextSessionActive) _vm.BeginText(x, y);
        _vm.SelectTextWordAt(x, y);
    }

    private void OnCanvasTextInput(object? sender, TextInputEventArgs e)
    {
        if (!_vm.TextSessionActive || e.Source is TextBox) return;
        if (e.Text is not { Length: > 0 } typed) return;
        _vm.TypeIntoText(typed);
        e.Handled = true;
    }

    /// <summary>What a key press means while type is being set.</summary>
    private enum TextKey
    {
        /// <summary>Acted on here. Mark it handled and stop.</summary>
        Consumed,

        /// <summary>
        /// Not ours, but not a shortcut either: stop, and leave the event
        /// <em>unhandled</em> so the framework can still turn it into a
        /// character.
        /// </summary>
        Character,

        /// <summary>Carry on to the shortcut dispatch.</summary>
        Shortcut,
    }

    /// <summary>
    /// The keys that mean something to type being set, as opposed to the
    /// characters, which arrive at <see cref="OnCanvasTextInput"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Escape sets the type rather than throwing it away</b>, which is the
    /// opposite of Photoshop and is chosen on the asymmetry: committing is a
    /// single undo step, so an artist who meant to discard is one Ctrl+Z from
    /// having done it — while an Escape that discarded would lose a typed title
    /// with nothing to recover it from. The key everybody presses to leave a
    /// mode should not be the destructive one.
    /// </para>
    /// <para>
    /// <b>Three answers rather than two, and the middle one is the whole bug
    /// this enum exists to fix.</b> A character key must be kept away from the
    /// shortcut dispatch — while a caret is up, <c>B</c> is a letter and not the
    /// brush — and it must <em>not</em> be marked handled, because a handled
    /// <c>KeyDown</c> never becomes a <c>TextInput</c>: the framework's key →
    /// character step is what a handled event cancels. Fusing "do not run
    /// shortcuts" with "mark handled" shipped a caret that could not take a
    /// letter, and every headless test passed because
    /// <c>KeyTextInput</c> injects a character without a key press and so never
    /// crosses this code at all. <c>TextTypingTests.PressingALetterKeyTypesIt</c>
    /// presses the key instead, and fails without this.
    /// </para>
    /// <para>
    /// Modified keys are the third answer: Ctrl+S was never going to be a
    /// character, and an artist should not have to finish a caption to save.
    /// </para>
    /// </remarks>
    private TextKey HandleTextSessionKey(KeyEventArgs e)
    {
        var accel = e.KeyModifiers.HasFlag(KeyModifiers.Control)
            || e.KeyModifiers.HasFlag(KeyModifiers.Alt)
            || e.KeyModifiers.HasFlag(KeyModifiers.Meta);

        switch (e.Key)
        {
            case Key.Escape:
                _vm.CommitText();
                return TextKey.Consumed;
            case Key.Enter when accel:
                _vm.CommitText();
                return TextKey.Consumed;
            case Key.Enter:
                _vm.TextNewline();
                return TextKey.Consumed;
            case Key.Back:
                _vm.TextBackspace();
                return TextKey.Consumed;
            case Key.Delete:
                _vm.TextDeleteForward();
                return TextKey.Consumed;
            // Shift is the one modifier that does not make a key a shortcut:
            // it extends the selection instead, which is why it is read here
            // rather than folded into `accel` above.
            case Key.Left:
                _vm.MoveTextCaret(-1, e.KeyModifiers.HasFlag(KeyModifiers.Shift));
                return TextKey.Consumed;
            case Key.Right:
                _vm.MoveTextCaret(1, e.KeyModifiers.HasFlag(KeyModifiers.Shift));
                return TextKey.Consumed;
            case Key.Home:
                _vm.TextCaretToEdge(end: false, e.KeyModifiers.HasFlag(KeyModifiers.Shift));
                return TextKey.Consumed;
            case Key.End:
                _vm.TextCaretToEdge(end: true, e.KeyModifiers.HasFlag(KeyModifiers.Shift));
                return TextKey.Consumed;
            // Ctrl+A while a caret is up is "select this type", not the
            // canvas-wide Select All — the same reading every application gives
            // it, and the reason it is caught before the shortcut dispatch.
            case Key.A when e.KeyModifiers.HasFlag(KeyModifiers.Control):
                _vm.SelectAllText();
                return TextKey.Consumed;
        }

        // Anything else is a character on its way to becoming one, or a
        // shortcut. Only the modified ones reach the shortcuts.
        return accel ? TextKey.Shortcut : TextKey.Character;
    }

    /// <summary>See the registration in the constructor (B417).</summary>
    private void OnArrowWithNothingFocused(object? sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Left or Key.Right or Key.Up or Key.Down)) return;
        var focused = FocusManager?.GetFocusedElement();
        if (focused is not null && !ReferenceEquals(focused, this)) return;
        OnKeyDown(sender, e);
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        // A document being read from disk (Q229): nothing is edited until it is
        // the document on screen. Swallowed, so a key does not reach a control
        // behind the cover either.
        if (_vm.IsCovered)
        {
            e.Handled = true;
            return;
        }

        // Don't hijack keys while the user is typing (layer rename, color hex, AI prompt).
        if (e.Source is TextBox) return;

        // Type being set on the canvas owns the keyboard, above every mode
        // below: an artist mid-word is not reaching for a tool.
        if (_vm.TextSessionActive)
        {
            switch (HandleTextSessionKey(e))
            {
                case TextKey.Consumed:
                    e.Handled = true;
                    return;
                // Deliberately not marked handled — see HandleTextSessionKey.
                // Returning here is what keeps it away from the shortcuts;
                // leaving it unhandled is what lets it become a letter.
                case TextKey.Character:
                    return;
            }
        }

        // Grid editing owns Escape: it is a mode, and a mode you cannot leave
        // with the key everybody tries first is a mode you are stuck in.
        if (_vm.ReferenceGridEditMode && e.Key == Key.Escape)
        {
            _vm.ReferenceGridEditMode = false;
            e.Handled = true;
            return;
        }

        // A reference picked up on the canvas lets go on Escape — the key
        // everybody tries first, and the same bargain every other selection
        // here makes (Q108). Above the shortcut switch so nothing else can
        // claim it while a reference is in hand.
        if (_vm.ReferenceSelectedOnCanvas && e.Key == Key.Escape)
        {
            _vm.ClearCanvasReferenceSelection();
            e.Handled = true;
            return;
        }

        // An active transform session owns Enter/Escape outright.
        if (_vm.TransformActive)
        {
            if (e.Key == Key.Enter)
            {
                CommitTransformFromGizmo();
                e.Handled = true;
                return;
            }
            if (e.Key == Key.Escape)
            {
                _vm.CancelTransform();
                e.Handled = true;
                return;
            }
        }

        // The crop frame owns them next, and for the transform's reason: while a
        // frame is up, Enter and Escape are what an artist reaches for to take
        // it or drop it. Escape resets the frame to the whole page rather than
        // putting the tool away — leaving the tool is picking another one, and
        // a key that did both would make "undo my drag" and "I am finished
        // cropping" the same gesture.
        if (_vm.CropFrame is not null)
        {
            if (e.Key == Key.Enter)
            {
                ApplyCropFrame();
                e.Handled = true;
                return;
            }
            if (e.Key == Key.Escape)
            {
                _vm.CancelCropFrame();
                e.Handled = true;
                return;
            }
        }

        // Isolation owns Escape and Enter for the same reason, and above the
        // shortcut switch for the same reason: a mode you cannot leave with the
        // key everybody tries first is a mode you are stuck in. Both keys mean
        // "done" here rather than "keep" and "discard" — every node drag was
        // already its own undo step, so there is nothing left to discard.
        if (_vm.PathEditActive && e.Key is Key.Escape or Key.Enter)
        {
            _vm.EndPathEdit();
            e.Handled = true;
            return;
        }

        // A pen path in progress owns the same two keys, and Backspace as well.
        // Above the shortcut switch for isolation's reason and one more: Delete
        // is `lines.delete` down there, and a pen halfway through a path is the
        // one moment where that key plainly means "take the last point off".
        // Only while the pen is in hand: a parked path (the session survives a
        // tool switch now) must not swallow Delete from the arrow's selection
        // or Escape from whatever mode the current tool is in.
        if (_vm.PenActive && _vm.IsPenTool)
        {
            if (e.Key is Key.Escape or Key.Enter)
            {
                // Both mean "done", and neither discards — see FinishPen. What
                // was drawn is one undo step, so Ctrl+Z is the way to lose it.
                _vm.FinishPen();
                e.Handled = true;
                return;
            }
            if (e.Key is Key.Back or Key.Delete)
            {
                _vm.RemoveLastPenNode();
                e.Handled = true;
                return;
            }
        }

        // Both edges go through one call: a press and a release are the same
        // question — what should the tool be now — and answering it in two
        // handlers is how a modifier gets stuck down when a key-up goes missing.
        _vm.ApplyHeldModifiers(e.KeyModifiers);

        var shortcutId = _shortcuts.IdFor(e, CurrentShortcutScope(sender));

        // A momentary tool key (B176): the press borrows, and the release
        // decides — a tap latches, a hold restores. The physical key is
        // remembered here because the release may arrive with different
        // modifiers than the press and would no longer resolve to the same
        // gesture; the key itself is the identity that survives that.
        if (shortcutId is not null
            && _shortcuts.Find(shortcutId)?.MomentaryTool is { } momentary)
        {
            _momentaryToolKey = (e.Key, momentary);
            _vm.BeginMomentaryTool(momentary);
            e.Handled = true;
            return;
        }

        switch (shortcutId)
        {
            case "file.save":
                // Deliberately the same path as the menu item rather than _vm.Save(): a
                // document with nowhere to go has to reach the picker, and duplicating
                // that decision here is how the two drift apart.
                OnSaveInPlaceClicked(this, e);
                e.Handled = true;
                break;
            case "file.saveAs":
                OnSaveClicked(this, e);   // the menu item's path, game write-back included (Q320)
                e.Handled = true;
                break;
            case "file.saveVersion":
                // Same path as the menu item, for the reason file.save gives:
                // the "is there anything to version" answer lives in one place.
                OnSaveVersionClicked(this, e);
                e.Handled = true;
                break;
            case "file.versionHistory":
                OnVersionHistoryClicked(this, e);
                e.Handled = true;
                break;
            case "file.saveAsImage":
                OnSaveAsImageClicked(this, e);
                e.Handled = true;
                break;
            case "file.exportImageSequence":
                OnExportImageSequenceClicked(this, e);
                e.Handled = true;
                break;
            case "file.sliceGameSheet":
                OnSliceGameSheetClicked(this, e);
                e.Handled = true;
                break;
            case "file.newGameClip":
                OnNewGameClipClicked(this, e);
                e.Handled = true;
                break;
            case "file.writeBackToGame":
                // Handled only when it acts, so a key bound here still reaches
                // whatever else wants it on a document that is not a game clip.
                if (_vm.CanWriteBackToGame)
                {
                    OnWriteBackToGameClicked(this, e);
                    e.Handled = true;
                }
                break;
            case "canvas.transform":
                if (!_vm.TransformActive) _vm.BeginTransform();
                break;
            case "canvas.transformLayer":
                _vm.BeginLayerTransform();
                break;
            case "canvas.transformBands":
                // Begins a session if there is not one, so the key is one press
                // rather than two — Ctrl+T then Ctrl+Shift+B is the sequence
                // nobody would guess, and band mode is a way of transforming
                // rather than a thing you do to a transform already open.
                if (!_vm.TransformActive) _vm.BeginTransform();
                ToggleTransformBands();
                e.Handled = true;
                break;
            case "canvas.transformCage":
                // Same shape as the bands: one press opens a session in cage mode.
                if (!_vm.TransformActive) _vm.BeginTransform();
                ToggleTransformCage();
                e.Handled = true;
                break;
            case "project.refresh":
                // Harmless with no project — the command guards on it — so this
                // does not need a HasProject check that could drift from the one
                // in the view model.
                _vm.ProjectDocker.RefreshFromDiskCommand.Execute(null);
                e.Handled = true;
                break;
            case "reference.board":
                OnOpenReferenceBoard(this, e);
                e.Handled = true;
                break;
            case "reference.refreshSource":
                _vm.RefreshReferenceSourceCommand.Execute(null);
                e.Handled = true;
                break;
            case "reference.openSource":
                _vm.OpenReferenceSourceCommand.Execute(null);
                e.Handled = true;
                break;
            case "effects.window":
                OnOpenEffects(this, e);
                e.Handled = true;
                break;
            case "project.window":
                // Harmless with no project, for the same reason as above: the
                // method guards on it rather than the key handler holding a
                // second copy of the condition.
                _ = OpenProjectWindowAsync();
                e.Handled = true;
                break;
            case "brush.editor":
                OpenBrushEditor(ToolOptionsGear);
                e.Handled = true;
                break;
            case "brush.presets":
                OnBrushPickerOpen(BrushPickerButton, e);
                BrushPickerButton.Flyout?.ShowAt(BrushPickerButton);
                e.Handled = true;
                break;
            case "project.libraryWindow":
                OpenLibraryWindow();
                e.Handled = true;
                break;
            case "diagnostics.inputTrace":
                ToggleInputTrace();
                e.Handled = true;
                break;
            case "diagnostics.writeFrames":
                WriteFrameCapture();
                e.Handled = true;
                break;
            case "image.resizeCanvas":
                _ = ResizeAsync(ViewModels.ResizeMode.Canvas);
                e.Handled = true;
                break;
            case "image.resizeImage":
                _ = ResizeAsync(ViewModels.ResizeMode.Image);
                e.Handled = true;
                break;
            // Both go through the window rather than straight to the view model
            // for ResizeAsync's reason: the paper is a different size than the
            // zoom and pan were chosen for, and a cropped canvas left half
            // off-screen reads as the crop having gone wrong.
            case "image.cropToSelection":
                CropToSelection();
                e.Handled = true;
                break;
            case "image.trimToDrawing":
                TrimToDrawing();
                e.Handled = true;
                break;
            case "timeline.insertKey":
                _vm.InsertKeyframeAtPlayhead();
                break;
            // The selection, or the playhead's cel when nothing is selected,
            // because a shortcut has no cel under a pointer — the menu route
            // passes the cel that was clicked.
            case "xsheet.delete":
                _vm.ClearCelAtPlayhead();
                e.Handled = true;
                break;
            case "xsheet.deleteAndPull":
                _vm.DeleteCelAtPlayhead();
                e.Handled = true;
                break;
            case "xsheet.insertBlankFrame":
                _vm.InsertBlankFrameAtPlayhead();
                e.Handled = true;
                break;
            case "xsheet.insertBlankKeyframe":
                _vm.InsertBlankKeyframeAtPlayhead();
                e.Handled = true;
                break;
            case "timeline.copyKeys":
                _vm.CopySelectedTimelineKeys();
                e.Handled = true;
                break;
            case "timeline.pasteKeys":
                _vm.PasteTimelineKeysAtPlayhead();
                e.Handled = true;
                break;
            case "timeline.playPause":
                _vm.TogglePlaybackCommand.Execute(null);
                break;
            case "canvas.undo":
                _vm.UndoCommand.Execute(null);
                break;
            case "canvas.redo":
            case "canvas.redoAlt":
                _vm.RedoCommand.Execute(null);
                break;
            case "timeline.prevFrame":
                _vm.CurrentFrameIndex = Math.Max(0, _vm.CurrentFrameIndex - 1);
                break;
            case "timeline.nextFrame":
                _vm.CurrentFrameIndex = Math.Min(_vm.Doc.Scene.FrameCount - 1, _vm.CurrentFrameIndex + 1);
                break;
            case "color.swap":
                _vm.SwapColorsCommand.Execute(null);
                break;
            case "color.reset":
                _vm.ResetColorsCommand.Execute(null);
                break;
            case "tool.brush":
                _vm.ActiveTool = ToolId.Brush; // back to the last-configured brush
                break;
            // tool.eraser and canvas.pickColor never reach this switch: they
            // carry MomentaryTool, so the branch above owns both their tap
            // (latch) and their hold (borrow and restore).
            case "tool.fill":
                _vm.ActiveTool = ToolId.Fill;
                break;
            case "tool.gradient":
                _vm.ActiveTool = ToolId.Gradient;
                break;
            case "tool.crop":
                _vm.ActiveTool = ToolId.Crop;
                break;
            case "tool.select":
                _vm.SelectToolCommand.Execute(ToolId.Select); // again = next variant
                break;
            case "select.all":
                _vm.SelectAllCommand.Execute(null);
                break;
            // Ctrl+C/X/V: the selection when one is up, else the whole layer,
            // and a paste is always a new layer above the active one (B474).
            // The decision is the view model's, where it can be tested.
            // A layer row or an X-sheet layer name having focus is the one case
            // where the key can only mean a layer, so it is checked first — the
            // focus is the artist's own statement of what they are working on.
            // A cel having focus is the same statement about a cel, short of a
            // selection on the canvas, which is the thing on screen.
            case "timeline.copyCel":
                if (LayerSurfaceHasFocus() && _vm.CopyLayers()) break;
                if (!_vm.HasCopyableSelection && FocusedCel() is { } copied)
                {
                    _vm.CopyCel(copied);
                    break;
                }
                _vm.EditCopy();
                break;
            case "timeline.cutCel":
                if (!_vm.HasCopyableSelection && FocusedCel() is { } cut)
                {
                    _vm.CutCel(cut);
                    break;
                }
                _vm.EditCut();
                break;
            case "timeline.pasteCel":
                if (LayerSurfaceHasFocus() && _vm.HasLayerClipboard && _vm.PasteLayers()) break;
                _vm.EditPaste();
                break;
            case "edit.copyLayers":
                _vm.CopyLayers();
                break;
            case "edit.pasteLayers":
                _vm.PasteLayers();
                break;
            case "edit.copyLines":
                _vm.CopySelectedLines();
                break;
            case "edit.cutLines":
                _vm.CutSelectedLines();
                break;
            case "edit.pasteLines":
                _vm.PasteLinesAsLayer();
                break;
            case "edit.breakSymbolLink":
                _vm.BreakSelectedLink();
                break;
            case "edit.makeSymbol":
                OnMakeSymbol(this, new RoutedEventArgs());
                break;
            case "select.none":
                _vm.DeselectCommand.Execute(null);
                break;
            case "select.invert":
                _vm.InvertSelectionCommand.Execute(null);
                break;
            case "select.cancel":
                _vm.CancelPolygon();
                _vm.CancelGradient();
                _vm.LineMatchMode = false;   // Q271: Esc finishes matching
                if (_vm.IsCleanupPending) _vm.CancelCleanupCommand.Execute(null);   // Q292: Esc cancels a cleanup preview
                return; // leave Escape unhandled so open flyouts still close
            case "docker.deleteLayer":
                _vm.DeleteActiveLayerCommand.Execute(null);
                break;
            case "docker.clearLayer":
                _vm.ClearActiveLayerCommand.Execute(null);
                break;
            case "docker.mergeDown":
                RequestMergeDown(null); // null = the active layer
                break;
            case "timeline.matchLines":
                _vm.LineMatchMode = !_vm.LineMatchMode;
                break;
            case "timeline.redrawInbetweens":
                _vm.RedrawInbetweensCommand.Execute(null);
                break;
            case "timeline.acceptSuggestedMatches":
                _vm.AcceptSuggestedMatchesCommand.Execute(null);
                break;
            case "timeline.cleanLines":
                _vm.CleanLinesCommand.Execute(null);
                break;
            case "timeline.cleanLinesTowardKeys":
                _vm.CleanLinesTowardKeysCommand.Execute(null);
                break;
            case "timeline.applyCleanup":
                _vm.ApplyCleanupCommand.Execute(null);
                break;
            case "timeline.cancelCleanup":
                _vm.CancelCleanupCommand.Execute(null);
                break;
            case "timeline.cleanNewInbetweens":
                _vm.CleanNewInbetweens = !_vm.CleanNewInbetweens;
                break;
            case "ai.reviewLines":
                _vm.ReviewLinesWithAiCommand.Execute(null);
                break;
            case "ai.reviewNewInbetweens":
                _vm.ReviewNewInbetweensWithAi = !_vm.ReviewNewInbetweensWithAi;
                break;
            case "docker.splitGroup":
                _vm.SplitGroupCommand.Execute(null);
                break;
            case "docker.traceLayer":
                RequestTrace(null);
                break;
            case "docker.clipToBelow":
                _vm.ToggleActiveLayerClippedCommand.Execute(null);
                break;
            case "docker.folderShape":
                _vm.ToggleActiveLayerFolderShapeCommand.Execute(null);
                break;
            case "docker.groupLayers":
                _vm.GroupLayersCommand.Execute(null);
                break;
            case "docker.newFolder":
                _vm.CreateLayerFolderCommand.Execute(null);
                break;
            case "docker.editMask":
                _vm.ToggleActiveLayerMaskEditingCommand.Execute(null);
                break;
            case "docker.gameClips":
                _vm.ToggleGameClipsDockerCommand.Execute(null);
                e.Handled = true;
                break;
            case "docker.motion":
                _vm.ToggleMotionDockerCommand.Execute(null);
                e.Handled = true;
                break;
            case "motion.keyHere":
                _vm.KeyLayerMotionHereCommand.Execute(null);
                e.Handled = true;
                break;
            case "motion.clearHere":
                _vm.ClearLayerMotionHereCommand.Execute(null);
                e.Handled = true;
                break;
            case "docker.effects":
                _vm.ToggleEffectsDockerCommand.Execute(null);
                break;
            // Flipping: hop between key drawings without leaving the pen.
            case "timeline.prevKey":
                _vm.PreviousKeyframeCommand.Execute(null);
                break;
            case "timeline.nextKey":
                _vm.NextKeyframeCommand.Execute(null);
                break;
            // With nothing to nudge, the arrows flip the animation instead.
            case "canvas.nudgeLeft":
                _vm.NudgeSelectionOrFlip(-1, 0);
                break;
            case "canvas.nudgeRight":
                _vm.NudgeSelectionOrFlip(1, 0);
                break;
            case "canvas.nudgeUp":
                _vm.NudgeSelectionOrFlip(0, -1);
                break;
            case "canvas.nudgeDown":
                _vm.NudgeSelectionOrFlip(0, 1);
                break;
            // Layer walking: rows show topmost first, so "above" is a higher scene index.
            case "docker.layerAbove":
                _vm.ActiveLayerIndex = Math.Min(_vm.Doc.Scene.Layers.Count - 1, _vm.ActiveLayerIndex + 1);
                break;
            case "docker.layerBelow":
                _vm.ActiveLayerIndex = Math.Max(0, _vm.ActiveLayerIndex - 1);
                break;
            case "canvas.mirror":
                Canvas.ToggleMirror();
                break;
            case "brush.symmetry":
                _vm.SymmetryEnabled = !_vm.SymmetryEnabled;
                break;
            case "brush.tileWrap":
                _vm.TileWrapEnabled = !_vm.TileWrapEnabled;
                break;
            case "canvas.resetView":
                Canvas.ResetView();
                break;
            case "canvas.rulers":
                _vm.Workspace.RulersVisible = !_vm.Workspace.RulersVisible;
                break;
            case "canvas.rigEditMode":
                _vm.RigEditMode = !_vm.RigEditMode;
                e.Handled = true;
                break;
            case "canvas.motionTrail":
                _vm.MotionTrail = !_vm.MotionTrail;
                break;
            case "canvas.spacingGhosts":
                _vm.SpacingGhosts = !_vm.SpacingGhosts;
                break;
            case "canvas.jumpArc":
                _vm.JumpArcOverlay = !_vm.JumpArcOverlay;
                break;
            case "canvas.walkReport":
                _vm.WalkReport = !_vm.WalkReport;
                break;
            case "timeline.nudgeToSpacing":
                _vm.NudgeToSpacing();
                break;
            case "timeline.detectContacts":
                _vm.DetectContacts();
                break;
            case "ai.inbetweenWithDirection":
                _ = _vm.AiInbetweenWithDirectionCommand.ExecuteAsync(null);
                break;
            case "ai.revise":
                _ = _vm.AiReviseCommand.ExecuteAsync(null);
                break;
            case "timeline.pinnedOnly":
                _vm.SheetPinnedOnly = !_vm.SheetPinnedOnly;
                break;
            case "timeline.pinLayer":
                _vm.ToggleActiveLayerSheetPin();
                break;
            case "canvas.analyseThroughCamera":
                _vm.AnalyseThroughCamera = !_vm.AnalyseThroughCamera;
                break;
            case "canvas.motionArc":
                _vm.MotionArcs = !_vm.MotionArcs;
                break;
            case "canvas.arcPrediction":
                _vm.ArcPrediction = !_vm.ArcPrediction;
                break;
            case "canvas.showGuides":
                _vm.Workspace.GuidesVisible = !_vm.Workspace.GuidesVisible;
                break;
            case "canvas.lockGuides":
                _vm.Workspace.GuidesLocked = !_vm.Workspace.GuidesLocked;
                break;
            case "canvas.lockReferences":
                _vm.Workspace.ReferencesLocked = !_vm.Workspace.ReferencesLocked;
                break;
            case "tool.move":
                _vm.SelectToolCommand.Execute(ToolId.Move);
                break;
            case "tool.arrow":
                _vm.SelectToolCommand.Execute(ToolId.Arrow);
                break;
            case "tool.directselect":
                _vm.SelectToolCommand.Execute(ToolId.DirectSelect);
                break;
            case "tool.pen":
                _vm.SelectToolCommand.Execute(ToolId.Pen);
                break;
            case "tool.text":
                _vm.SelectToolCommand.Execute(ToolId.Text);
                break;
            case "tool.shape":
                _vm.SelectToolCommand.Execute(ToolId.Shape);
                break;
            case "tool.width":
                _vm.SelectToolCommand.Execute(ToolId.Width);
                break;
            case "tool.bone":
                _vm.SelectToolCommand.Execute(ToolId.Bone);
                break;
            case "armature.posingMode":
                _vm.PosingMode = !_vm.PosingMode;
                break;
            case "armature.weightPaint":
                _vm.WeightPainting = !_vm.WeightPainting;
                break;
            case "armature.weightAdd":
                _vm.ArmWeightBrush(Lightbox.Core.Documents.WeightBrushMode.Add);
                break;
            case "armature.weightSubtract":
                _vm.ArmWeightBrush(Lightbox.Core.Documents.WeightBrushMode.Subtract);
                break;
            case "armature.weightSmooth":
                _vm.ArmWeightBrush(Lightbox.Core.Documents.WeightBrushMode.Smooth);
                break;
            case "armature.deleteBone":
                _vm.DeleteBoneCommand.Execute(null);
                break;
            case "armature.insertPoseDrawing":
                _vm.InsertPoseDrawingCommand.Execute(null);
                break;
            case "lines.simplify":
                _vm.SimplifyLineCommand.Execute(null);
                break;
            case "lines.delete":
                _vm.DeleteSelectedLinesCommand.Execute(null);
                break;
            // B173. Delete asks the marquee first and falls back to the lines,
            // so the decision lives in the command rather than being split
            // between here and there — this is the case the shortcut registry
            // exists to keep honest, and a branch in the key handler is exactly
            // what the Configure window cannot see.
            case "select.clear":
                _vm.DeleteSelectionContentsCommand.Execute(null);
                break;
            case "select.fillBackground":
                _vm.FillSelectionWithBackgroundCommand.Execute(null);
                break;
            case "lines.recolour":
                _vm.RecolourSelectedLinesCommand.Execute(null);
                break;
            // Sizing by eye used to be Shift+drag on the canvas. Shift is the
            // constraint key now, everywhere, so the brush keeps the two keys
            // every other application binds this to.
            case "brush.smaller":
                _vm.BrushSize = Math.Max(1, _vm.BrushSize - BrushSizeStep(_vm.BrushSize));
                break;
            case "brush.larger":
                _vm.BrushSize = Math.Min(500, _vm.BrushSize + BrushSizeStep(_vm.BrushSize));
                break;
            default:
                return; // unbound or context-gated: not ours
        }
        e.Handled = true;
    }

    private async void OnConfigureClicked(object? sender, RoutedEventArgs e)
    {
        await new ConfigureWindow(_shortcuts, _vm).ShowDialog(this);
        // A rebind has to reach the menu labels, or they advertise the old key.
        ShowSaveGestures();
        ShowGuideGestures();
    }

    /// <summary>
    /// Open the project window — Q29's second surface.
    /// </summary>
    /// <remarks>
    /// Modal on the main window, like Configure and Export. It edits the same
    /// manifest the docker is showing, and two surfaces writing one project with
    /// neither knowing about the other is the class of bug B61 was; the docker
    /// re-reads on close through the same <c>changed</c> callback every other
    /// edit uses.
    /// </remarks>
    private async Task OpenProjectWindowAsync()
    {
        if (_vm.ProjectDocker.Project is not { } project) return;
        var window = new Views.ProjectWindow(project, () => _vm.ProjectDocker.MarkManifestChanged());
        // What creation needs, supplied rather than reached for: the same
        // blank document every other creator makes, the docker's dirty set so
        // the save writes what the window made, and the save itself so
        // "created" means "on disk" — the window is used between drawings,
        // where a pending badge would only defer the question.
        window.ViewModel.NewDocument = _vm.NewProjectDocument;
        window.ViewModel.DocumentCreated = _vm.ProjectDocker.MarkDirty;
        window.ViewModel.RequestSave = () => _vm.SaveProject();
        // The export plan runs from the window's Export tab through the
        // docker's own resolution and bookkeeping — one export, two surfaces.
        window.ViewModel.ResolveExport = _vm.ProjectDocker.ResolveExport;
        window.ViewModel.RecordExport = _vm.ProjectDocker.RecordExport;
        // Opening a row goes through the same two callbacks the docker's
        // double-click uses, so a document opened from the window focuses the
        // tab it is already in rather than arriving in a second one. The window
        // closes itself afterwards — it is modal, and a tab behind it is
        // invisible — and the Refresh below then runs as it does on any close.
        window.ViewModel.OpenDocument = _vm.OpenProjectDocument;
        window.ViewModel.OpenSheet = _vm.OpenProjectSheet;
        // The history for a row, wired the way the docker's is: a revert saves
        // the project first and reloads whatever tab shows the file after.
        window.ViewModel.HistoryFor = _vm.HistoryFor;
        // The docker's watch keeps running behind the modal window, and a folder
        // made or deleted on disk meanwhile changes the manifest both show.
        Action followDisk = window.ViewModel.Rebuild;
        _vm.ProjectDocker.SyncedWithDisk += followDisk;
        try
        {
            await window.ShowDialog(this);
        }
        finally
        {
            _vm.ProjectDocker.SyncedWithDisk -= followDisk;
        }
        _vm.ProjectDocker.Refresh();
    }

    private async void OnProjectWindowClicked(object? sender, RoutedEventArgs e) =>
        await OpenProjectWindowAsync();

    private void OnCropToSelectionClicked(object? sender, RoutedEventArgs e) => CropToSelection();

    private void OnTrimToDrawingClicked(object? sender, RoutedEventArgs e) => TrimToDrawing();

    /// <summary>
    /// Crop the paper to the marquee, then refit the view.
    /// </summary>
    /// <remarks>
    /// The refit is <see cref="ResizeAsync"/>'s, for its reason: the view was
    /// framed for paper that is now a different size. Only on a crop that
    /// actually changed something — resetting the view after a refused crop
    /// would throw away the artist's zoom to report that nothing happened.
    /// </remarks>
    private void CropToSelection()
    {
        if (_vm.CropToSelection()) Canvas.ResetView();
    }

    /// <summary>Crop the paper to the ink, then refit the view.</summary>
    /// <inheritdoc cref="CropToSelection" path="/remarks"/>
    private void TrimToDrawing()
    {
        if (_vm.TrimToDrawing()) Canvas.ResetView();
    }

    private async void OnResizeCanvasClicked(object? sender, RoutedEventArgs e) =>
        await ResizeAsync(ViewModels.ResizeMode.Canvas);

    private async void OnResizeImageClicked(object? sender, RoutedEventArgs e) =>
        await ResizeAsync(ViewModels.ResizeMode.Image);

    /// <summary>
    /// Ask for a size, then hand it to the view model and refit the view.
    /// </summary>
    /// <remarks>
    /// The view is refitted because the paper is a different size than the one
    /// the current zoom and pan were chosen for — leaving a grown canvas half
    /// off-screen reads as the resize having gone wrong.
    /// </remarks>
    private async Task ResizeAsync(ViewModels.ResizeMode mode)
    {
        var dialog = new Views.ResizeDialog(_vm.Doc.Scene, mode);
        await dialog.ShowDialog(this);
        if (!dialog.Confirmed) return;
        if (_vm.ApplyResize(dialog.Choice)) Canvas.ResetView();
    }

    /// <summary>
    /// The tip workshop. A window rather than a docker because making a tip is
    /// not something you do mid-stroke, and a panel for it would cost layout
    /// space in every session that never opens one.
    /// </summary>
    private async void OnBrushTipsClicked(object? sender, RoutedEventArgs e) =>
        await new BrushTipsWindow(_vm).ShowDialog(this);

    /// <summary>
    /// The brush library — import, rename, remove.
    /// </summary>
    /// <remarks>
    /// Reached from three places on purpose: the Edit menu, the brush options page, and the
    /// bottom of the picker flyout. The picker is where an artist is standing when they notice
    /// they have forty brushes they did not choose, and making them close it and go to a menu
    /// is the friction that left the collection sitting there.
    /// <para>
    /// The picker's flyout is hidden first. Opening a modal from inside a flyout leaves the
    /// flyout floating over it, which looks like two windows arguing.
    /// </para>
    /// </remarks>
    private async void OnBrushLibraryClicked(object? sender, RoutedEventArgs e)
    {
        if (BrushPickerButton?.Flyout is { } picker) picker.Hide();
        await new BrushLibraryWindow(_vm).ShowDialog(this);
        RefreshBrushPickerButton();
    }

    /// <summary>
    /// Ctrl+Shift+click on the canvas: make the layer under it active, and bring
    /// its row into view.
    /// </summary>
    /// <remarks>
    /// The scroll is the confirmation. A pick that lands on a row scrolled out of
    /// the docker would otherwise change nothing the artist can see but the status
    /// line (ui-critic, in review). Posted, because the row's highlight and any
    /// rebuild of the list happen on the way out of the property change.
    /// </remarks>
    private void OnLayerPickClicked(double x, double y, double tolerance)
    {
        if (!_vm.PickLayerAt(x, y, tolerance)) return;
        Dispatcher.Post(() =>
        {
            var row = _vm.LayerPanelItems.OfType<ViewModels.LayerRow>().FirstOrDefault(r => r.IsActive);
            // ScrollIntoView rather than the row's container: the list is
            // virtualizing, so a row off screen has no container to ask.
            if (row is not null) LayerList.ScrollIntoView(row);
        });
    }
}
