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
    // ---- active tool ----------------------------------------------------------

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEraser))]
    [NotifyPropertyChangedFor(nameof(ShowsEffectOptions))]
    [NotifyPropertyChangedFor(nameof(PointerIntent))]
    [NotifyPropertyChangedFor(nameof(PointerRefusal))]
    [NotifyPropertyChangedFor(nameof(ActiveToolIcon))]
    [NotifyPropertyChangedFor(nameof(IsBrushTool))]
    [NotifyPropertyChangedFor(nameof(IsEraserTool))]
    [NotifyPropertyChangedFor(nameof(EraserMode))]
    [NotifyPropertyChangedFor(nameof(IsPaintingTool))]
    [NotifyPropertyChangedFor(nameof(IsFillTool))]
    [NotifyPropertyChangedFor(nameof(IsSelectTool))]
    [NotifyPropertyChangedFor(nameof(IsPickerTool))]
    [NotifyPropertyChangedFor(nameof(IsGradientTool))]
    [NotifyPropertyChangedFor(nameof(IsMoveTool))]
    [NotifyPropertyChangedFor(nameof(IsCropTool))]
    [NotifyPropertyChangedFor(nameof(ReachesGuides))]
    // Missing, and it cost the whole shape options group: nothing ever told
    // the bar the tool had changed, so IsVisible stayed false and there was no
    // way to pick a shape.
    [NotifyPropertyChangedFor(nameof(IsShapeTool))]
    [NotifyPropertyChangedFor(nameof(IsPaintTool))]
    [NotifyPropertyChangedFor(nameof(MakesSizedMarks))]
    [NotifyPropertyChangedFor(nameof(IsArrowTool))]
    [NotifyPropertyChangedFor(nameof(IsDirectSelectTool))]
    [NotifyPropertyChangedFor(nameof(IsPenTool))]
    [NotifyPropertyChangedFor(nameof(IsWidthTool))]
    [NotifyPropertyChangedFor(nameof(IsBoneTool))]
    [NotifyPropertyChangedFor(nameof(IsTextTool))]
    [NotifyPropertyChangedFor(nameof(ActiveToolLabel))]
    [NotifyPropertyChangedFor(nameof(ActiveToolHasNoPanelOptions))]
    [NotifyPropertyChangedFor(nameof(UsesGenericToolOptions))]
    private ToolId _activeTool = ToolId.Brush;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectVariantGlyph))]
    [NotifyPropertyChangedFor(nameof(IsFreehandVariant))]
    [NotifyPropertyChangedFor(nameof(IsPolygonVariant))]
    [NotifyPropertyChangedFor(nameof(IsBoxVariant))]
    [NotifyPropertyChangedFor(nameof(IsEllipseVariant))]
    [NotifyPropertyChangedFor(nameof(IsWandVariant))]
    private SelectVariant _activeSelectVariant = SelectVariant.Freehand;

    /// <summary>
    /// Switching shape lets a half-drawn polygon go, the way switching tool
    /// already did.
    /// </summary>
    /// <remarks>
    /// <b>B316.</b> <see cref="LeaveToolStateBehind"/> has cancelled the
    /// polygon on a tool change since B147 stated the rule — modal work does
    /// not outlive the thing that can finish it — but a variant change is not a
    /// tool change: <c>ActiveTool</c> stays <see cref="ToolId.Select"/> the
    /// whole time, so nothing fired. The half-drawn trail then stayed on screen
    /// under the new shape with no gesture left that could close it: the box
    /// does not take vertices, and the double-click that would have closed it
    /// belongs to a tool the artist is no longer holding. It read as the first
    /// selection refusing to go away.
    /// <para>
    /// Only the polygon, deliberately. A <em>committed</em> selection is not
    /// modal work and must survive the switch — an artist reaching for a
    /// different shape to add to or subtract from what they have is the whole
    /// reason Shift and Alt exist here.
    /// </para>
    /// </remarks>
    partial void OnActiveSelectVariantChanged(SelectVariant value) =>
        CancelPolygonInProgress();

    public bool IsFreehandVariant => ActiveSelectVariant == SelectVariant.Freehand;

    public bool IsPolygonVariant => ActiveSelectVariant == SelectVariant.Polygon;

    public bool IsBoxVariant => ActiveSelectVariant == SelectVariant.Box;

    public bool IsEllipseVariant => ActiveSelectVariant == SelectVariant.Ellipse;

    public bool IsWandVariant => ActiveSelectVariant == SelectVariant.Wand;

    public bool IsBrushTool => ActiveTool == ToolId.Brush;

    /// <summary>The active tool's icon, for the Quick options bar's left edge.</summary>
    public Avalonia.Media.Geometry? ActiveToolIcon =>
        Rendering.IconSet.Resolve(Rendering.IconSet.ForTool(ActiveTool));

    /// <summary>
    /// What the pointer should say the active tool will do over the active
    /// layer — bound straight onto the canvas control.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The decision itself is <see cref="Rendering.CanvasCursor"/>, which is
    /// pure and tested without a window; this only gathers the facts. Keeping
    /// the gathering here and the rule there is what stops the canvas control
    /// and anything else that reports the same refusal from drifting apart.
    /// </para>
    /// <para>
    /// <b>Two of the five facts are still assumed, and they are the two that
    /// vary per pixel rather than per layer:</b> whether the pointer is inside
    /// the selection and whether there is paint under it for an alpha-locked
    /// layer. Both need a hover position the view model is not told about yet,
    /// so they are left at their permissive default — the cursor under-reports
    /// rather than lying, which is the right way round for a refusal.
    /// </para>
    /// </remarks>
    public Rendering.CanvasCursorKind PointerIntent =>
        // The Bone tool is the one whose gesture changes under the pointer,
        // so it asks what is beneath rather than what is in hand. Everything
        // else does one thing wherever it presses.
        ActiveTool == ToolId.Bone
            ? Rendering.CanvasCursor.ForBone(HoveredBoneGrab, PosingMode, WeightPainting)
            : Rendering.CanvasCursor.For(ActiveTool, CurrentTarget, _hoverModifiers);

    /// <summary>
    /// The +/− the pointer wears when a press would add or carve: the weight
    /// brush's own mode while it is armed, the held Shift/Alt over a
    /// combining tool otherwise. Refreshed with <see cref="PointerIntent"/> —
    /// the two travel together everywhere.
    /// </summary>
    public Rendering.CursorBadge PointerBadge =>
        ActiveTool == ToolId.Bone && WeightPainting
            ? WeightBrushMode switch
            {
                Core.Documents.WeightBrushMode.Add => Rendering.CursorBadge.Add,
                Core.Documents.WeightBrushMode.Subtract => Rendering.CursorBadge.Subtract,
                _ => Rendering.CursorBadge.None,
            }
            : Rendering.CanvasCursor.CombineBadge(ActiveTool, _hoverModifiers);

    /// <summary>What the pointer is over, through the same hit-test the gesture uses.</summary>
    private Rendering.BoneGrab HoveredBoneGrab =>
        _hoverPoint is { } p
            ? Rendering.ArmatureOverlay.Hit(BoneChromes, p.X, p.Y, _hoverScale).Grab
            : Rendering.BoneGrab.None;

    private double _hoverScale = 1.0;

    /// <summary>Why the active tool would do nothing here, or null.</summary>
    /// <remarks>
    /// Nothing shows this yet: the application has no status line, and inventing
    /// one to carry a sentence is a bigger decision than this change. The
    /// pointer already refuses, which is the half an artist notices; this is the
    /// half that says why, and it is ready for the surface that will hold it.
    /// </remarks>
    public string? PointerRefusal =>
        Rendering.CanvasCursor.Refusal(ActiveTool, CurrentTarget, _hoverModifiers);

    /// <summary>Whether the refusal has anything to say, for the status line.</summary>
    public bool HasPointerRefusal => PointerRefusal is not null;

    private Rendering.CanvasTarget CurrentTarget
    {
        get
        {
            var alphaLocked = ActiveLayer.AlphaLocked;
            return new Rendering.CanvasTarget(
                LayerHidden: !ActiveLayer.Visible,
                LayerLocked: ActiveLayer.Locked,
                AlphaLocked: alphaLocked,
                // B456: asked of the drawing, not of the pixel under the
                // pointer — alpha lock stops nothing while there is paint
                // anywhere a brush or a drag could reach.
                NothingToPaintOn: alphaLocked && _hoverPoint is not null && !DrawingHasPaint(),
                // The one that needs a place. With the pointer off the canvas
                // there is no place, so it stays permissive — the cursor
                // under-reports rather than inventing a refusal.
                OutsideSelection:
                    _hoverPoint is { } b && !InsideSelection(b.X, b.Y),
                // Q104: what makes Ctrl mean "take hold of this" rather than
                // "fetch that colour". Not a place, so no hover point is
                // needed — and false without a selection, which is the state
                // that leaves the eyedropper exactly as it was.
                SelectionToMove: HasSelection,
                CtrlAltPaints: ActiveTool == ToolId.Brush && HasBrushAlternate(Services.BrushAlternate.Second));
        }
    }

    /// <summary>
    /// Re-ask the mapping, because something it reads has changed underneath it.
    /// </summary>
    /// <remarks>
    /// <b>Needed because a layer's flags are plain properties on a document
    /// model that raises nothing.</b> `Layer.Visible` and `Layer.Locked` are set
    /// through the editor so they undo correctly, and neither notifies — so
    /// hiding the layer you are drawing on would otherwise leave the pointer
    /// still promising a stroke until you happened to switch tools.
    /// </remarks>
    public void RefreshPointerIntent()
    {
        OnPropertyChanged(nameof(PointerIntent));
        OnPropertyChanged(nameof(PointerBadge));
        OnPropertyChanged(nameof(PointerRefusal));
        OnPropertyChanged(nameof(HasPointerRefusal));
    }

    private Avalonia.Input.KeyModifiers _hoverModifiers;
    private (double X, double Y)? _hoverPoint;

    /// <summary>
    /// The pointer moved: remember where, and re-ask what the tool would do.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>This is what lets the last two refusals be true rather than assumed.</b>
    /// Whether the pointer is inside the selection and whether there is paint
    /// under an alpha-locked brush are the only two facts that vary pixel by
    /// pixel rather than per layer, so they need a position and nothing else did.
    /// </para>
    /// <para>
    /// <b>Bounded, as invariant 6 requires.</b> The selection test is
    /// point-in-polygon over the outline — proportional to the contour, not to
    /// the canvas — where <c>SelectionMask</c> would rasterise a full
    /// <c>w × h</c> mask on every move. The alpha read is one pixel, and only
    /// when the layer is alpha-locked, because that is the only case whose
    /// answer is used.
    /// </para>
    /// </remarks>
    public void UpdatePointerContext(
        double x, double y, Avalonia.Input.KeyModifiers modifiers, double scale = 1.0)
    {
        _hoverPoint = (x, y);
        _hoverModifiers = modifiers;
        _hoverScale = scale;
        RefreshPointerIntent();
        RefreshPickPreview();
        RefreshCursorInk();
        RefreshFillPreview();
    }

    /// <summary>The pointer left the canvas: stop claiming to know where it is.</summary>
    public void ClearPointerContext()
    {
        if (_hoverPoint is null) return;
        _hoverPoint = null;
        RefreshPointerIntent();
        RefreshPickPreview();
        RefreshCursorInk();
        RefreshFillPreview();
    }

    /// <summary>
    /// Re-read the colour under the pointer, or drop it when nothing would be
    /// picked there.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Called from the pointer paths and from the tool change, and from
    /// nowhere else.</b> The canvas already coalesces hover reports to one per
    /// document pixel crossed, so this runs when the answer can actually have
    /// changed rather than per pointer event — which is what makes a composite
    /// read affordable here at all. The tool change is the other moment: an
    /// artist who presses <c>I</c> without moving the pointer, or borrows the
    /// eyedropper by holding Ctrl mid-stroke, has changed the answer without
    /// moving anything.
    /// </para>
    /// <para>
    /// Not folded into <see cref="RefreshPointerIntent"/>, which is called from
    /// layer edits and stroke commits where a bitmap read would be a cost paid
    /// for nothing.
    /// </para>
    /// </remarks>
    private void RefreshPickPreview() =>
        PickPreviewHex =
            PointerIntent == Rendering.CanvasCursorKind.Pick && _hoverPoint is { } p
                ? PickedColorHexAt(p.X, p.Y)
                : null;

    /// <summary>
    /// Which ink the brush ring is drawn in — see <see cref="CursorContrast"/>
    /// for why there is only one line to ink.
    /// </summary>
    [ObservableProperty]
    private CursorInk _brushCursorInk = CursorInk.Dark;

    /// <summary>Where the ink was last decided, in stroke coordinates.</summary>
    private (double X, double Y)? _inkSampledAt;

    /// <summary>
    /// How far the ring's line stands off the artwork, 0 to 1 —
    /// <b>Configure ▸ Drawing</b>.
    /// </summary>
    /// <remarks>
    /// <b>A preference and not a brush setting.</b> Invariant 4 keeps anything
    /// that decides a pixel on the stroke, so that changing a setting can never
    /// repaint finished work; the ring is chrome drawn over the composite and
    /// recorded nowhere, so it is free to be a preference — and it needs to be
    /// one, because the right answer depends on the panel and the eyes in front
    /// of it rather than on the drawing.
    /// </remarks>
    public double BrushRingContrast
    {
        get => Rendering.CursorContrast.ClampContrast(Settings.BrushRingContrast);
        set
        {
            var clamped = Rendering.CursorContrast.ClampContrast(value);
            if (Math.Abs(Settings.BrushRingContrast - clamped) < 1e-6) return;
            Settings.BrushRingContrast = clamped;
            Settings.Save();
            OnPropertyChanged();
        }
    }

    /// <summary>The width of the ring's line in screen pixels — <b>Configure ▸ Drawing</b>.</summary>
    /// <inheritdoc cref="BrushRingContrast" path="/remarks"/>
    public double BrushRingWidth
    {
        get => Rendering.CursorContrast.ClampWidth(Settings.BrushRingWidth);
        set
        {
            var clamped = Rendering.CursorContrast.ClampWidth(value);
            if (Math.Abs(Settings.BrushRingWidth - clamped) < 1e-6) return;
            Settings.BrushRingWidth = clamped;
            Settings.Save();
            OnPropertyChanged();
        }
    }

    /// <summary>
    /// Re-decide the ring's ink from the artwork under the pointer.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>This adds a composite read to ordinary brush hover, which
    /// <see cref="RefreshPickPreview"/> only paid for while the eyedropper was
    /// armed</b> — so it is bounded twice over. It is called from the hover path,
    /// which the canvas does not raise while a gesture is in flight, so no
    /// pointer event during a stroke pays for it (invariant 6, and the same
    /// reasoning as the note on <c>CanvasControl.PointerHovered</c>). And it
    /// re-samples only after the pointer has moved a step scaled to the brush,
    /// rather than on every document pixel crossed.
    /// </para>
    /// <para>
    /// <b>Absent rather than stale is the wrong rule here</b>, which is where this
    /// differs from the pick preview beside it. A ring whose ink dropped out the
    /// moment the pointer crossed the edge of the paper would flash; the artwork
    /// stops but the ring does not. So a sample that cannot be taken leaves the
    /// last one standing, and the only thing cleared is the position, so the next
    /// hover inside the paper samples immediately.
    /// </para>
    /// </remarks>
    private void RefreshCursorInk()
    {
        // The eyedropper draws its own ring and hides the brush one, and it is
        // already reading the composite for the swatch — sampling again here
        // would be the same pixel fetched twice for two gizmos, one of which is
        // not on screen.
        if (_hoverPoint is not { } p || PointerIntent == CanvasCursorKind.Pick)
        {
            _inkSampledAt = null;
            return;
        }

        // Scaled to the brush, because that is what makes the cost bounded
        // without making the ring feel stale: a wide ring's centre crosses tones
        // slowly, and a fine one is small enough that its ink barely shows.
        var step = Math.Max(2.0, BrushCursorDiameter / 8);
        if (_inkSampledAt is { } last &&
            Math.Abs(p.X - last.X) < step && Math.Abs(p.Y - last.Y) < step)
        {
            return;
        }

        if (PickedColorHexAt(p.X, p.Y) is not { } hex) return;
        if (ColorSpace.HexToRgb(hex) is not { } rgb) return;

        _inkSampledAt = p;
        static byte Channel(double v) => (byte)Math.Round(Math.Clamp(v, 0, 1) * 255);
        BrushCursorInk = CursorContrast.Choose(
            new SKColor(Channel(rgb.R), Channel(rgb.G), Channel(rgb.B)), BrushCursorInk);
    }

    /// <summary>Whether a stroke coordinate falls inside the active selection.</summary>
    /// <remarks>
    /// Even-odd, matching <c>BrushEngine.PathFromContours</c> — a hole in a
    /// selection is outside it, and the cursor has to agree with the renderer
    /// about that or it forbids in the wrong places.
    /// </remarks>
    private bool InsideSelection(double x, double y)
    {
        if (!HasSelection) return true;
        // Surface space: the contours are the mask's, and so is the question.
        var (px, py) = (x - Scene.Left, y - Scene.Top);
        var inside = false;
        foreach (var contour in _selectionContours)
        {
            for (int i = 0, j = contour.Count - 1; i < contour.Count; j = i++)
            {
                var a = contour[i];
                var b = contour[j];
                if (a.Y > py != b.Y > py &&
                    px < (b.X - a.X) * (py - a.Y) / (b.Y - a.Y) + a.X)
                {
                    inside = !inside;
                }
            }
        }
        return inside;
    }

    /// <summary>Whether the drawing under the playhead on the active layer has any paint.</summary>
    /// <remarks>
    /// <para>
    /// Only asked when the layer is alpha-locked, because that is the only time
    /// the answer changes what the pointer says.
    /// </para>
    /// <para>
    /// <b>Read off the record, not off the pixels</b> (B456). The pixel under
    /// the pointer's centre was the wrong question, and asking it cost a lookup
    /// in the frame cache on every pointer move — a whole-drawing render on the
    /// UI thread whenever that missed. A drawing with a stroke, stored pixels
    /// or a placed symbol has something to paint on; a stroke that erased
    /// everything is the one case this over-allows, and allowing is the side
    /// to be wrong on.
    /// </para>
    /// </remarks>
    private bool DrawingHasPaint() =>
        ExposureSheet.ExposedFrame(ActiveLayer, CurrentFrameIndex) is { } frame
        && (frame.Strokes.Count > 0
            || !string.IsNullOrEmpty(frame.PngBase64)
            || frame.Placements is { Count: > 0 });

    /// <summary>
    /// Tell the view the paper moved, after a resize changed the origin.
    /// </summary>
    /// <remarks>
    /// <c>Scene.OriginX</c> is a plain field on the document model, so nothing
    /// is raised when a resize changes it — and every pointer conversion in the
    /// canvas reads it. Without this the tools would keep converting against the
    /// old corner, which lands strokes exactly one resize out of place.
    /// <para>
    /// <b>A resize is not the only way the corner moves (B502).</b> Opening a
    /// grown document, switching to its tab, and undoing or redoing a resize
    /// all change it too, and none of them came here — so the canvas drew on a
    /// grown document with the previous one's corner, and every stroke was
    /// recorded the grown distance from the pen. <see cref="OnDocumentChanged"/>
    /// is where every one of those lands, and it asks
    /// <see cref="SyncDocumentOrigin"/>.
    /// </para>
    /// </remarks>
    public void RefreshDocumentOrigin()
    {
        _announcedOrigin = DocumentOrigin;
        OnPropertyChanged(nameof(DocumentOrigin));
    }

    /// <summary>The corner the canvas was last told about.</summary>
    private Avalonia.PixelPoint _announcedOrigin;

    /// <summary>
    /// Announce the corner only when it differs from the one the canvas holds —
    /// a comparison, because this runs on every edit including each stroke commit.
    /// </summary>
    private void SyncDocumentOrigin()
    {
        if (DocumentOrigin != _announcedOrigin) RefreshDocumentOrigin();
    }

    /// <summary>
    /// Apply a resize the artist confirmed, as one undo step — more when type
    /// was still being typed, a pen line still being placed or a transform
    /// still open, each of which is finished first as its own step. An image
    /// resize clears the selection.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>One <c>Perform</c> around the whole thing</b>, and that is not
    /// bookkeeping: an image resize walks every stroke, clip contour, guide,
    /// camera key, symbol placement and collision box in the document. An artist
    /// who had to press undo once per stroke would have lost the drawing.
    /// </para>
    /// <para>
    /// Here rather than in the window because it changes the document, and
    /// because everything that has to be told afterwards — the origin the
    /// pointer converts against, the caches, the snapshot — is already this
    /// type's to notify. The window's remaining job is the window: show the
    /// dialog, then refit the view to paper that is now a different size.
    /// </para>
    /// </remarks>
    public bool ApplyResize(ResizeDialogViewModel choice)
    {
        // An open pen-path edit and a text block being typed each hold a
        // working copy of what they edit. Left open across an image resize,
        // the next node drag or keystroke wrote that copy back at the old size
        // (B462's review). The path edit ends — every node drag was already
        // its own undo step — and the type is set, so what was typed is in
        // the document before the resize walks it rather than lost.
        if (choice.IsImage)
        {
            EndPathEdit();
            CommitText();
            // The same failure for every other session that holds places at
            // the old size (B465). A transform is confirmed where the canvas
            // can confirm it — as leaving its frame does — and dropped where
            // it cannot; a pen line still being placed is finished, so it is
            // in the drawing before the resize walks it.
            ConfirmTransformBeforeLeaving();
            if (TransformActive) CancelTransform();
            FinishPen();
            if (PenActive) CancelPen();
            // The selection is drawn round part of the drawing at the old
            // size, and it lives outside the document, so an undo of the
            // resize cannot take it back down: scaled with the drawing, it was
            // left at twice the size on the restored page (the adversary). It
            // is cleared instead — a marquee is quick to draw again, and a
            // wrong one clips every mark made inside it.
            Deselect();
        }
        var changed = false;
        _editor.Perform(doc => changed = choice.Apply(doc, new Lightbox.Raster.PixelResampler()));
        if (!changed) return false;

        // A crop frame is a rectangle on the page, and the page is a different
        // size now: it starts again on the new one, for either kind of resize
        // — and again after an undo or a redo that changes the page back
        // (RestartCropFrameIfThePageMoved).
        if (CropFrame is not null) BeginCropFrame();

        RefreshDocumentOrigin();
        _publish.InvalidateWholeCanvas();
        PublishSnapshot();
        RefreshThumbnails();
        AiStatus = choice.IsImage
            ? $"Resized the image to {Scene.Width} × {Scene.Height}."
            : $"Resized the canvas to {Scene.Width} × {Scene.Height}.";
        return true;
    }

    /// <summary>The black arrow — picks things (lines, guides, symbols) rather than an area of pixels.</summary>
    public bool IsArrowTool => ActiveTool == ToolId.Arrow;

    /// <summary>The white arrow — nodes and handles on one isolated line.</summary>
    public bool IsDirectSelectTool => ActiveTool == ToolId.DirectSelect;

    /// <summary>The pen — places nodes and draws the curve between them.</summary>
    public bool IsPenTool => ActiveTool == ToolId.Pen;

    /// <summary>The width tool — drag off a line to fatten it, towards it to thin it.</summary>
    public bool IsWidthTool => ActiveTool == ToolId.Width;

    public bool IsEraserTool => ActiveTool == ToolId.Eraser;

    /// <summary>
    /// The bar's eraser toggle (Q211): on puts the eraser in hand, off the
    /// brush. Krita's erase switch, answered with the eraser this app already
    /// has — it keeps its own brush, so "erase with this brush" is the Alt
    /// stroke, not this.
    /// </summary>
    public bool EraserMode
    {
        get => IsEraserTool;
        set
        {
            if (value == IsEraserTool) return;
            SelectToolCommand.Execute(value ? ToolId.Eraser : ToolId.Brush);
        }
    }

    /// <summary>
    /// Brush or eraser — the two tools whose marks go through
    /// <c>BrushEngine.StampStroke</c> and so the two that paint under symmetry.
    /// The symmetry section of the quick bar is gated on this rather than on
    /// each tool, so it is one section and not two copies.
    /// </summary>
    public bool IsPaintingTool => ActiveTool is ToolId.Brush or ToolId.Eraser;

    public bool IsFillTool => ActiveTool == ToolId.Fill;

    public bool IsSelectTool => ActiveTool == ToolId.Select;

    public bool IsPickerTool => ActiveTool == ToolId.Picker;

    public bool IsGradientTool => ActiveTool == ToolId.Gradient;

    public bool IsMoveTool => ActiveTool == ToolId.Move;

    /// <summary>The crop frame — drag a rectangle, Enter takes the paper down to it.</summary>
    public bool IsCropTool => ActiveTool == ToolId.Crop;

    /// <summary>
    /// Whether the tool in hand reaches for guides — picks them, moves them,
    /// and shows their numbers.
    /// </summary>
    /// <remarks>
    /// <b>B215.</b> Two tools, one answer, asked by everything that used to ask
    /// <see cref="IsMoveTool"/> about guides: the grab gate on the canvas, the
    /// emphasis the rig is drawn with, and the options bar and panel. They had
    /// drifted apart — the Arrow could select a guide through a hit test of its
    /// own while the bar stayed blank and the drag gate stayed shut — and one
    /// property is what stops them drifting again.
    ///
    /// <para>
    /// Not the whole answer on its own: hiding or locking the guides overrides
    /// it, whatever tool is in hand. That half lives with the workspace, which
    /// is where those two switches are.
    /// </para>
    /// </remarks>
    public bool ReachesGuides => ActiveTool is ToolId.Move or ToolId.Arrow;

    public bool IsBoneTool => ActiveTool == ToolId.Bone;

    /// <summary>Brush or eraser — the tools whose strokes the brush-parameter flyout edits.</summary>
    public bool IsPaintTool => ActiveTool is ToolId.Brush or ToolId.Eraser;

    /// <summary>
    /// Whether the tool in hand makes a mark that takes the pinned Size and
    /// Opacity — brush, eraser, and shape, because a shape is a stroke drawn
    /// with the loaded brush. The Quick options bar disables (never hides)
    /// its fixed section on this, per Q70.
    /// </summary>
    public bool MakesSizedMarks => ActiveTool is ToolId.Brush or ToolId.Eraser or ToolId.Shape;

    /// <summary>The active tool, named for the Tool options panel's header.</summary>
    public string ActiveToolLabel => ActiveTool switch
    {
        ToolId.Brush => "Brush",
        ToolId.Eraser => "Eraser",
        ToolId.Fill => "Fill",
        ToolId.Select => "Select",
        ToolId.Gradient => "Gradient",
        ToolId.Shape => "Shape",
        ToolId.Move => "Move",
        ToolId.Picker => "Colour picker",
        ToolId.Arrow => "Arrow",
        ToolId.DirectSelect => "Direct select",
        ToolId.Pen => "Pen",
        ToolId.Width => "Width",
        // B221. It fell through to ToString() and read "Bone", which is the
        // right word by luck rather than by decision — the fallback is there so
        // a tool added tomorrow shows *something*, not so a shipped tool can
        // skip the table. Every other tool whose label differs from its enum
        // name is in here; the one that agreed by accident was the one nobody
        // noticed was missing.
        ToolId.Bone => "Bone",
        ToolId.Crop => "Crop",
        _ => ActiveTool.ToString(),
    };

    /// <summary>
    /// Tools whose whole vocabulary already fits on the bar — the Tool options
    /// panel has nothing to add for them, and says so instead of going blank.
    /// </summary>
    public bool ActiveToolHasNoPanelOptions => ActiveTool is
        ToolId.Move or ToolId.Picker or ToolId.Arrow or
        ToolId.DirectSelect or ToolId.Pen or ToolId.Width;

    /// <summary>
    /// Whether the Tool options docker shows the generic per-tool pages
    /// rather than a tool's own panel.
    /// </summary>
    /// <remarks>
    /// <b>The Bone tool is excluded because its panel is a sibling in the same
    /// host, and the generic page sat invisibly on top of it.</b> The page had
    /// nothing to show for the Bone tool, so it rendered as nothing — and
    /// still hit-tested, which made every control under it dead to the mouse
    /// while keyboard shortcuts worked. "Unresponsive" was this overlay, not
    /// the controls; a control that cannot be clicked does not exist, however
    /// correctly it is wired.
    /// </remarks>
    public bool UsesGenericToolOptions => !IsPaintTool && !IsBoneTool;

    /// <summary>Eyedropper click: the color under the cursor (what the eye sees, incl. paper).</summary>
    public void PickColorAt(double x, double y)
    {
        if (PickedColorHexAt(x, y) is { } hex) ColorHex = hex;
    }

    /// <summary>
    /// The colour the eyedropper would take at a document position, or null
    /// where it would take none.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>One definition, because two things ask.</b> The click sets the colour
    /// and the ring around the pointer promises what the click will set — and a
    /// promise computed separately from the thing it promises is a promise that
    /// will eventually be broken, quietly, in the case nobody tested. The paper
    /// fallback below is exactly such a case: transparent pixels resolve to the
    /// paper colour, and a preview that had not been told would show the ring's
    /// top half empty over most of a fresh drawing.
    /// </para>
    /// <para>
    /// Null for "off the paper" rather than a colour, so the caller can tell
    /// nothing-to-pick apart from picked-something-transparent. The click uses
    /// it to leave the colour alone; the ring uses it to not appear.
    /// </para>
    /// </remarks>
    public string? PickedColorHexAt(double x, double y)
    {
        var (px, py) = ToSurface(x, y);
        if (px < 0 || py < 0 || px >= Scene.Width || py >= Scene.Height) return null;
        var color = SampleVisibleComposite(px, py);
        return color.Alpha == 0
            ? Scene.TransparentBackground ? "#ffffff" : Scene.BackgroundColor
            : $"#{color.Red:x2}{color.Green:x2}{color.Blue:x2}";
    }

    /// <summary>
    /// The colour under the pointer while the eyedropper is armed, for the ring
    /// the canvas draws around it — null whenever there is no ring to draw.
    /// </summary>
    /// <remarks>
    /// Absent rather than stale. It is cleared the moment the pointer leaves the
    /// canvas or the tool stops being an eyedropper, so the canvas never has to
    /// decide whether what it was handed is still true.
    /// </remarks>
    [ObservableProperty]
    private string? _pickPreviewHex;

    /// <summary>
    /// What marking on a held cel does.
    /// </summary>
    /// <remarks>
    /// A preference, not document data, and the default is the animator's
    /// answer: a hold is somebody else's drawing shown again, and drawing on
    /// it silently rewrites the frame you were holding — every mark you make
    /// at frame 4 appears at frame 3 as well, which is a very confusing way to
    /// ruin a hold. Keying first means the timeline shows a new drawing where
    /// you made one — and since Q197 that drawing starts blank, like the next
    /// sheet of paper, with the copy kept as a choice.
    /// <para>
    /// Read by exact name only, so anything else in the file — a typo, a
    /// number, a value from a later version — falls back to the default
    /// rather than to whichever member happens to have that ordinal. The
    /// retired <c>StartANewDrawing</c> is rewritten on load
    /// (<c>AppSettings.MigrateHoldDrawing</c>) and would land here too.
    /// </para>
    /// </remarks>
    public HoldDrawing DrawingOnAHold
    {
        // TryParse alone would take "1" as an ordinal; the round trip through
        // the name is what makes it exact, and allocates nothing.
        get => Enum.TryParse<HoldDrawing>(Settings.DrawingOnAHold, out var v)
               && Enum.GetName(v) == Settings.DrawingOnAHold
            ? v
            : HoldDrawing.StartABlankDrawing;
        set
        {
            if (DrawingOnAHold == value) return;
            Settings.DrawingOnAHold = value.ToString();
            Settings.Save();
            OnPropertyChanged();
        }
    }

    public IReadOnlyList<HoldDrawing> HoldDrawingChoices { get; } = Enum.GetValues<HoldDrawing>();

    /// <summary>
    /// Timeline-context shortcut (I): key the picked cel, or the playhead's on
    /// the layer being drawn on when none is picked.
    /// </summary>
    /// <remarks>
    /// Through <see cref="InsertFrameAtPlayhead"/>, the Animation menu's item,
    /// so the key and the menu cannot mean different cels. They were two
    /// methods, and after Q224 only the menu's knew which cel was picked.
    /// </remarks>
    public void InsertKeyframeAtPlayhead() => InsertFrameAtPlayhead(FrameRole.Key);

    /// <summary>The tool button's icon, so it says which selection it will make.</summary>
    /// <remarks>
    /// The wand variant used to be U+1FA84, an emoji: full colour beside eleven
    /// monoline glyphs on the platforms that had the character, and an empty box
    /// on the ones that did not.
    /// </remarks>
    public Avalonia.Media.Geometry? SelectVariantGlyph =>
        Rendering.IconSet.Resolve(Rendering.IconSet.ForSelect(ActiveSelectVariant));

    /// <summary>Compat view of the tool (old XAML/tests): eraser vs everything else painting as brush.</summary>
    public bool IsEraser
    {
        get => ActiveTool == ToolId.Eraser;
        set => ActiveTool = value ? ToolId.Eraser : ToolId.Brush;
    }

    partial void OnActiveToolChanged(ToolId value)
    {
        // The bound sliders edit the active tool's brush configuration.
        NotifyBrushProperties();
        OnPropertyChanged(nameof(LazyRadiusForCursor));
        // Display, so it belongs above the borrow guard below: picking up the
        // eyedropper without moving the pointer still has to put the ring on —
        // and picking up the bucket has to trace what a click would flood.
        RefreshPickPreview();
        // And the same for the ring the eyedropper was covering: putting the
        // brush back has to re-ink it, which a pointer that has not moved will
        // not do on its own.
        RefreshCursorInk();
        RefreshFillPreview();

        // A borrow is not a decision — see MainViewModel.Momentary.cs. Everything
        // below is about an artist choosing to leave a tool, and holding Ctrl is
        // not that. The two lines above are display, which a borrow does want:
        // the picker's cursor is the whole reason the borrow is legible.
        //
        // Everything that throws modal work away lives below this line, the
        // half-drawn lasso included. It was above it, which was harmless only
        // because the Select tool is not borrowable — and "harmless because of
        // a fact recorded somewhere else" is what makes adding a row to the
        // table a thing to reason about instead of a thing to do.
        if (_suppressToolSideEffects) return;

        LeaveToolStateBehind(value);
    }

    /// <summary>
    /// What choosing a tool does to the one being left: modal work is let go.
    /// </summary>
    /// <remarks>
    /// Separate from <see cref="OnActiveToolChanged"/> because a momentary
    /// key's tap-latch (B176) needs to run these consequences *after* the
    /// switch: the press borrowed without side effects — it could not know yet
    /// whether it was a tap or a hold — and the release finding a tap makes the
    /// switch a decision retroactively.
    /// </remarks>
    private void LeaveToolStateBehind(ToolId value)
    {
        // B208. Reaching for a tool means you are done transforming, so the
        // session goes — and it discards rather than applies, because the
        // preview was never an edit (invariant 1) and committing the document
        // from a gesture that never said "apply" is the worse mistake of the
        // two. Enter is still the only thing that writes.
        //
        // Unconditional on the tool being chosen, unlike everything below it:
        // there is no tool that can go on working a gizmo session, the Move
        // tool included — that one opens a session of its own on the press.
        //
        // Worth knowing that the comment below has claimed this behaviour since
        // B147 ("Every other modal thing here behaves the same way ... the
        // transform session") and the line was never here. Ctrl+T then survived
        // every tool change while the canvas quietly went back to painting,
        // which is the other half of what B208 reported.
        if (TransformActive) CancelTransform();

        CancelPolygonInProgress();

        // B147: leaving the arrow lets the lines go. A stroke selection is only
        // reachable from the arrow — nothing else moves, recolours or deletes it
        // — so a highlight that outlives the tool is drawn state pointing at a
        // capability the artist no longer has. Every other modal thing here
        // behaves the same way (the polygon above it, the transform session),
        // which is why this is one line rather than a mode.
        if (value != ToolId.Arrow) ClearStrokeSelection();

        // B147's rule again, applied to a reference picked up on the canvas
        // (Q108): the box and its grips point at a gesture only the Arrow has,
        // so leaving the Arrow has to take them off the screen.
        if (value != ToolId.Arrow) ClearCanvasReferenceSelection();

        // B215: the same rule, applied to the category it had been leaving out.
        // Guides are picked by the Arrow and by the Move tool, so a selection
        // survives between those two — that is one capability handed between
        // two tools that both have it, not drawn state outliving its tool. Any
        // other tool and it goes, for the reason above it: a guide left lit
        // while the brush paints over it is pointing at something the artist
        // can no longer do.
        if (!ReachesGuides) Selection.ClearGuideSelection();

        // Same one-line rule for the hover preview: it is drawn state that only
        // the white arrow can act on, so it must not outlive the tool. Without
        // this the last-hovered line keeps its points on screen while the brush
        // is painting over them.
        if (value != ToolId.DirectSelect) ClearPathHover();

        // B217: the same one-line rule for the whole-line preview. It belongs
        // to the two tools that take a whole line, and outside them it is an
        // outline drawn over artwork nothing is about to pick up.
        if (value is not (ToolId.Arrow or ToolId.Width)) ClearStrokeHover();

        // The pen parks rather than committing: the path in progress survives
        // the switch, stays traced on screen, and the pen resumes it. It used
        // to finish here — which kept the work (right) but ended a path the
        // artist meant to come back to (wrong). Enter and Escape are still the
        // deliberate finish, and neither discards.
        if (value != ToolId.Pen) ParkPen();

        // Type, on the other hand, is set rather than parked or thrown away.
        // The pen can park because a half-drawn path is still on screen and
        // still the pen's; a caret cannot, because nothing but the text tool can
        // show it — so leaving with a word half typed would either lose it or
        // hide it. Setting it keeps the work and costs one Ctrl+Z to change your
        // mind, which is the same asymmetry Escape is chosen on.
        if (value != ToolId.Text) CommitText();
        // Picking the tool is what fills the font list and settles which face
        // new type is set in. It used to wait for a click on the font button,
        // so the button read "Loading…" until an artist pressed the one control
        // whose label was telling them it was not ready — and the browser was
        // empty behind it.
        else EnsureFontsLoaded();

        // B147's shape one tool along, and phase 2 shipped it: the node overlay
        // is drawn whatever the tool is, so leaving isolation for the brush left
        // glyphs on screen over a line nothing could reshape any more. Only the
        // tools that can still work the session keep it — the white arrow that
        // edits nodes and the width tool that shares it. The black arrow used to
        // keep it too, and that read as stuck: its clicks answer to isolation's
        // lock, so the artist saw nodes they could not drag and other lines that
        // would not select. Choosing a tool that cannot work the session is
        // leaving it.
        if (value is not (ToolId.DirectSelect or ToolId.Width)) EndPathEdit();

        // The crop frame is the tool, the way the rig is the Bone tool (Q81):
        // picking Crop opens a frame on the whole page, and leaving the tool
        // drops it. An unapplied frame surviving the switch would be a
        // rectangle drawn over the artwork that nothing can act on any more —
        // the same one-line rule as the four above.
        if (value == ToolId.Crop) BeginCropFrame(); else EndCropFrame();
    }

    [RelayCommand]
    private void SelectTool(ToolId tool)
    {
        if (tool == ToolId.Select && ActiveTool == ToolId.Select)
        {
            CycleSelectVariant();
            return;
        }
        ActiveTool = tool;
    }

    /// <summary>Pressing the selection shortcut repeatedly cycles its variants.</summary>
    public void CycleSelectVariant()
    {
        ActiveSelectVariant = ActiveSelectVariant switch
        {
            SelectVariant.Freehand => SelectVariant.Polygon,
            SelectVariant.Polygon => SelectVariant.Box,
            SelectVariant.Box => SelectVariant.Ellipse,
            SelectVariant.Ellipse => SelectVariant.Wand,
            _ => SelectVariant.Freehand,
        };
    }

    [RelayCommand]
    private void SelectVariantOf(SelectVariant variant)
    {
        ActiveSelectVariant = variant;
        ActiveTool = ToolId.Select;
    }

    // ---- magic wand -------------------------------------------------------------

    [ObservableProperty]
    private double _wandTolerance = 32;

    /// <summary>Openings up to this many pixels read as closed for the wand.</summary>
    [ObservableProperty]
    private double _wandGapPx;

    /// <summary>Sample the composited visible layers instead of only the active one.</summary>
    [ObservableProperty]
    private bool _wandSampleAllLayers = true;

    /// <summary>Magic-wand click: select the connected color region at a document position.</summary>
    public void WandSelectAt(double x, double y, bool add, bool subtract)
    {
        if (ActiveTool != ToolId.Select || IsPlaying) return;
        var result = WandRegion(x, y, report: true);
        if (result is null) return;
        int w = Scene.Width, h = Scene.Height;
        var contours = new List<List<StrokePoint>> { result.Outer };
        contours.AddRange(result.Holes);
        ApplySelectionMask(MaskFromContours(contours, w, h), add, subtract);
    }

    /// <summary>
    /// The region a wand click would select — the one function behind the
    /// click and the hover preview, like <c>FillRegion</c> beside it.
    /// </summary>
    /// <param name="report">
    /// Put the "nothing there" answers on the status line. The click wants
    /// them; a hover asking the same question does not get to nag.
    /// </param>
    private FloodFill.Result? WandRegion(double x, double y, bool report = false)
    {
        int w = Scene.Width, h = Scene.Height;
        SKBitmap? owned = null;
        try
        {
            SKBitmap sample;
            if (WandSampleAllLayers)
            {
                owned = CompositeVisibleLayers();
                sample = owned;
            }
            else
            {
                var frame = ExposureSheet.ExposedFrame(ActiveLayer, CurrentFrameIndex);
                if (frame is null)
                {
                    if (report) AiStatus = "The active layer has nothing drawn to select here.";
                    return null;
                }
                sample = _cache.Get(frame, w, h);
            }

            var (wandX, wandY) = ToSurface(x, y);
            var result = FloodFill.Fill(
                sample, wandX, wandY,
                new FloodFill.Options(WandTolerance, WandGapPx));
            if (result is null && report) AiStatus = "Nothing selectable at that spot.";
            return result;
        }
        finally
        {
            owned?.Dispose();
        }
    }

    // ---- transform tool (Ctrl+T) ------------------------------------------------

    [ObservableProperty]
    private TransformScope _transformScope = TransformScope.ActiveCel;

    public IReadOnlyList<TransformScope> TransformScopeChoices { get; } = Enum.GetValues<TransformScope>();

    /// <summary>
    /// The scope a gesture carries for as long as its session is open, or
    /// null when the session is the artist's own.
    /// </summary>
    /// <remarks>
    /// <b>B403.</b> The Move tool decides its scope from the modifier — this
    /// drawing, or with Ctrl every drawing on the layer — and used to say so by
    /// writing <see cref="TransformScope"/>. Nothing put it back, so a Ctrl-drag
    /// left the setting on the whole layer and the next Ctrl+T moved every
    /// drawing while the artist looked at one; and a plain drag quietly reset a
    /// scope they had chosen. A gesture's scope is the gesture's, so it lives
    /// here and ends with the session. <see cref="BeginLayerTransform"/> is the
    /// second gesture that carries one (Q216).
    /// </remarks>
    private TransformScope? _gestureScope;

    private void SetGestureScope(TransformScope? scope)
    {
        if (_gestureScope == scope) return;
        _gestureScope = scope;
        OnPropertyChanged(nameof(SessionTransformScope));
    }

    /// <summary>
    /// What the open session actually collects: this drawing while picked lines
    /// pin it there (B223), else the gesture's scope, else the setting.
    /// </summary>
    /// <remarks>
    /// The pin is folded in here rather than left to <c>CollectTransformFrames</c>
    /// alone, because the Scope combo reads this: without it the page said
    /// "This layer, every frame" over a session holding one drawing.
    /// </remarks>
    internal TransformScope EffectiveTransformScope =>
        ScopeIsPinnedToThisCel ? TransformScope.ActiveCel : _gestureScope ?? TransformScope;

    /// <summary>
    /// What the Scope combo shows and sets: the scope the open session is
    /// really using, so a whole-layer gesture reads as one on the page.
    /// </summary>
    /// <remarks>
    /// Bound to <see cref="TransformScope"/> directly, the combo said "This
    /// drawing" while a Ctrl-drag moved every drawing on the layer — the page
    /// contradicting the canvas. Picking a scope here is the artist taking the
    /// session over, so it drops the gesture's scope and becomes the setting.
    /// </remarks>
    public TransformScope SessionTransformScope
    {
        get => EffectiveTransformScope;
        set
        {
            if (value == EffectiveTransformScope) return;
            var restartHere = TransformScope == value; // no change event will restart it
            _gestureScope = null;
            TransformScope = value;
            if (restartHere && TransformActive) BeginTransform();
            OnPropertyChanged();
        }
    }

    partial void OnTransformScopeChanged(TransformScope oldValue, TransformScope newValue) =>
        OnPropertyChanged(nameof(SessionTransformScope));

    /// <summary>
    /// Transform every drawing on the active layer at once — one box round all
    /// of them, one pivot, one undo step. Returns whether a session opened.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Q216.</b> The scope has existed all along; what was missing was a way
    /// to it that did not start with a transform on the wrong drawings and a
    /// trip to a combo on a page that only exists while one is open. Resizing a
    /// character across a cycle is the job: one shared pivot scales the drawing
    /// <i>and its motion</i>, so a jump keeps its proportion to the figure.
    /// </para>
    /// <para>
    /// The scope is the gesture's, like Move's Ctrl-drag, so the Ctrl+T after it
    /// is back on whatever the setting says.
    /// </para>
    /// </remarks>
    /// <summary>
    /// Say how many drawings an open session will change, when it reaches
    /// past the one on screen.
    /// </summary>
    /// <remarks>
    /// Q216. A scope that spans frames changes drawings the artist cannot see
    /// while they drag, which is exactly what B403 did silently; the count is
    /// what keeps the deliberate version from feeling like that one. Distinct
    /// drawings, not cels — a cycle on 2s held across 24 frames is 12.
    /// </remarks>
    private void SayHowManyDrawingsMove(string verb)
    {
        var scope = EffectiveTransformScope;
        if (scope is TransformScope.ActiveCel || ScopeIsPinnedToThisCel) return;
        var n = _transform.Frames.Count;
        var drawings = n == 1 ? "1 drawing" : $"{n} drawings";
        AiStatus = scope is TransformScope.ActiveLayerAllFrames
            ? $"{verb} {drawings} on {ActiveLayer.Name}"
            : $"{verb} {drawings} — {TransformScopeText.Label(scope).ToLowerInvariant()}";
    }

    public bool BeginLayerTransform()
    {
        if (TransformActive) return false;
        // Picked lines live on one drawing, so the session would quietly hold
        // that one and nothing else — a command doing less than it says.
        if (ScopeIsPinnedToThisCel)
        {
            AiStatus = "Lines are picked on this drawing — deselect them (Ctrl+D) to transform every frame of the layer.";
            return false;
        }
        SetGestureScope(TransformScope.ActiveLayerAllFrames);
        if (BeginTransform()) return true;
        SetGestureScope(null);
        return false;
    }

    /// <summary>Pixel solver for raster baselines (strokes never resample).</summary>
    [ObservableProperty]
    private TransformSampling _transformSampling = TransformSampling.Bilinear;

    public IReadOnlyList<TransformSampling> TransformSamplingChoices { get; } = Enum.GetValues<TransformSampling>();

    [ObservableProperty]
    private bool _transformActive;


    /// <summary>Session started/restarted: bounds of the transformable content (doc space).</summary>
    public event Action<double, double, double, double>? TransformBegun;

    public event Action? TransformEnded;

    /// <summary>Start (or restart) a transform session over the current scope.</summary>
    /// <param name="gizmo">
    /// Raise <see cref="TransformBegun"/> so the canvas puts a handled box
    /// round the drawing. The Move tool passes false: it is one drag with no
    /// handles, and a gizmo appearing under the pointer for the length of a
    /// nudge is noise.
    /// </param>
    /// <param name="filter">
    /// What moves, overriding the selection the session would derive. Only the
    /// line drag passes this (B223): a drag on a line you are holding moves
    /// that line, whatever else happens to be selected elsewhere, because
    /// direct manipulation cannot mean something other than the thing under
    /// your hand.
    /// </param>
    /// <summary>
    /// The paper, in stroke coordinates — what a baseline is bounded by.
    /// </summary>
    /// <remarks>
    /// The origin is added, not assumed zero: a page that has been cropped or
    /// grown leftward starts somewhere other than (0,0), and stroke
    /// coordinates are the space the transform works in. The crop path's own
    /// <c>DrawingBounds</c> builds the identical rectangle for the identical
    /// reason.
    /// </remarks>
    private SKRect PaperRect() => new(
        Scene.Left, Scene.Top, Scene.Left + Scene.Width, Scene.Top + Scene.Height);

    public bool BeginTransform(bool gizmo = true, Func<Stroke, bool>? filter = null)
    {
        if (RefusedOnMovedLayer("Transforming")) return false;
        using var perf = PerfLog.Begin("transform.begin");
        if (!CanEdit(ActiveLayer, "transform it")) return false;
        var frames = CollectTransformFrames();
        // B381: judged and boxed as the canvas shows them — posed, where the
        // rig poses them at this playhead. A restart re-poses, since the
        // playhead or the pose may have moved between sessions.
        _posedViews.Clear();
        var shown = PosedViews(frames);
        // B433: a session whose subject is the selection cuts pixels by it as
        // well as strokes. Decided before the filter is derived, because the
        // filter alone cannot say whether it came from the selection or from
        // picked lines.
        TakePixelRegion(selectionIsTheSubject: filter is null);
        filter ??= DerivedTransformFilter(shown);
        // B302: the box round the drawing as it LOOKS, not as the record
        // remembers it. TransformOps.Bounds walked stroke points and nothing
        // else, so the handles wrapped rubbed-out ink — and, the half that was
        // not cosmetic, a frame that is nothing but imported pixels measured as
        // empty and this method refused it. See VisibleDrawingBounds for why
        // wrapping the strokes in StrokeRecordCleaner is the wrong fix.
        var bounds = VisibleDrawingBounds.Of(shown, filter, PaperRect(), BaselineInsideRegion);
        if (frames.Count == 0 || bounds is null)
        {
            AiStatus = "Nothing to transform in this scope.";
            if (TransformActive) CancelTransform();
            return false;
        }
        // A restart is a new session with possibly a different selection, and
        // this one is keyed to nothing but the session it was built for.
        _previewSplit = null;
        _transform.Begin(frames, filter);
        _transform.MovingBounds = PreviewMovingBounds(shown, filter, BaselineInsideRegion);
        // B225: the gizmo's own box, which is what a move lines up against a
        // guide. Set from the same value the gizmo is raised with below, so the
        // box that snaps and the box on screen cannot disagree.
        _transform.SnapBounds = bounds.Value;
        _transform.HeldToKey.AddRange(HeldCelsNeedingKey());
        SayHowManyDrawingsMove("Transforming");
        SayWhichSelectedLayersStayed();
        _transformLayers = [.. Scene.Layers];
        TransformActive = true;
        // A restart can change the range — a new scope, a new marking, a
        // selection that now limits it — so the shares are worked out again,
        // and a ramp the session can no longer hold is switched off (Q216).
        _rampPlan = null;
        if (RampOverFrames && !RampAvailable) RampOverFrames = false;
        OnPropertyChanged(nameof(RampAvailable));
        // The session's controls live in the Tool options docker now (Q70), so
        // starting a transform with the docker closed must open it — Apply and
        // Cancel have keys, but scope, sampling and perspective would otherwise
        // be reachable only through a panel the artist cannot see.
        OpenToolOptions();
        var b = bounds.Value;
        if (gizmo) TransformBegun?.Invoke(b.Left, b.Top, b.Right, b.Bottom);
        return true;
    }

    /// <summary>
    /// What a transform started from a menu or a key should move, or null for
    /// the whole scope.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>B223. The marquee wins when both are up</b> — the owner's call
    /// against the recommendation, recorded in Q97 with what it costs. The
    /// recommendation was to let the tool in hand decide, reusing
    /// <c>ObjectSelectionIsTheSubject</c>, which <c>Ctrl+A</c> and <c>Ctrl+D</c>
    /// already share. The cost of this order is precise and worth naming here
    /// rather than only in the question: a marquee left up somewhere off screen
    /// silently outranks the lines you can see highlighted, and that is the
    /// state hardest to notice you are in. <see cref="TransformSubject"/> is
    /// what pays it back — the session says which one it took.
    /// </para>
    /// <para>
    /// <b>A line selection is not consulted at all when a marquee is up</b>,
    /// rather than being intersected with it. Two filters ANDed would mean a
    /// transform that moves neither what you marqueed nor what you picked, and
    /// there is no way to show that on a canvas.
    /// </para>
    /// </remarks>
    /// <param name="frames">
    /// The frames the session is opening over. The marquee's classification is
    /// taken here, once, against what is VISIBLE on them — a stroke is judged
    /// by the points a later erasure has not taken away, and one none of whose
    /// ink survives is never taken at all (B297; StrokePicker's rule three).
    /// Judging per call on raw geometry is how a lasso around a redrawn nose
    /// used to lift the rubbed-out previous nose from under its eraser. Held
    /// by id because a commit on a held cel clones the drawing, and the clone
    /// keeps its stroke ids (Frame.Clone).
    /// </param>
    private Func<Stroke, bool>? DerivedTransformFilter(List<Frame> frames)
    {
        if (HasSelection)
        {
            int w = Scene.Width, h = Scene.Height;
            var mask = MaskFromContours(_selectionContours, w, h);
            var moving = new HashSet<string>();
            foreach (var frame in frames)
            {
                foreach (var index in TransformErasures.MovingWithin(frame.Strokes, mask, w, h, PaperCorner))
                {
                    moving.Add(frame.Strokes[index].Id);
                }
            }
            return s => moving.Contains(s.Id);
        }
        return StrokeSelectionFilter();
    }

    /// <summary>The picked lines as a filter, or null when nothing is picked.</summary>
    /// <remarks>
    /// By id, because the session outlives the list it was built from — the
    /// same reason <c>SelectionManager</c> holds ids, one layer up.
    /// </remarks>
    private Func<Stroke, bool>? StrokeSelectionFilter() =>
        HasStrokeSelection ? s => Selection.IsStrokeSelected(s.Id) : null;

    /// <summary>
    /// What the live session is moving, in the artist's words.
    /// </summary>
    /// <remarks>
    /// The visible half of the precedence above. A transform that quietly took
    /// the marquee when the lines were the thing on screen is the failure the
    /// chosen order makes possible, so the session says which it took instead
    /// of leaving it to be discovered on release.
    /// </remarks>
    public string TransformSubject =>
        !TransformActive ? ""
        : HasSelection ? "the selection"
        : HasStrokeSelection ? (Selection.SelectedStrokeIds.Count == 1
            ? "the selected line" : $"{Selection.SelectedStrokeIds.Count} selected lines")
        : CelScopeLayers() is { Count: > 1 } layers && EffectiveTransformScope is TransformScope.ActiveCel
            ? $"{layers.Count} layers"
        : "this drawing";
}
