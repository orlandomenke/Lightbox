using CommunityToolkit.Mvvm.ComponentModel;
using Lightbox.App.Rendering;
using Lightbox.App.Services;
using Lightbox.Core.Documents;
using Lightbox.Core.Geometry;
using Lightbox.Core.Timeline;
using SkiaSharp;

namespace Lightbox.App.ViewModels;

/// <summary>What each <see cref="RampEase"/> is called on the Transform page.</summary>
public static class RampEaseText
{
    public static string Label(RampEase ease) => ease switch
    {
        RampEase.EaseIn => "Ease in",
        RampEase.EaseOut => "Ease out",
        RampEase.EaseInOut => "Ease in and out",
        _ => "Even",
    };

    public static readonly Avalonia.Data.Converters.IValueConverter Converter =
        new Avalonia.Data.Converters.FuncValueConverter<RampEase, string>(Label);
}

/// <summary>
/// A transform that ramps over the frames (Q216): none of it on the first
/// drawing of the range, all of it on the last, eased in between.
/// </summary>
/// <remarks>
/// <para>
/// <b>The box is the end state.</b> What the artist drags is the transform the
/// last drawing gets; the drawing at the playhead shows its own share of it and
/// each onion ghost shows its own, so the ramp is visible in the ghosts while
/// the box is being dragged. That was the owner's pick over opening the session
/// on the range's last drawing, which would have moved the playhead unasked.
/// </para>
/// <para>
/// <b>A share belongs to where a drawing starts showing</b>, so holds keep
/// their timing — a cycle on 2s moves on 2s. A drawing exposed at more than
/// one place is <b>split into copies</b> at commit, one per place, because one
/// drawing cannot stand in two positions; that is what lets a looping cycle
/// become one that travels (Q216, the owner's pick). Drawings outside the range
/// never change: a drawing that is also exposed outside it is copied at every
/// place inside it.
/// </para>
/// <para>
/// Box mode only — perspective, bands and the cage apply in full — and whole
/// drawings only: a ramp under a selection would be a different feature.
/// </para>
/// </remarks>
public partial class MainViewModel
{
    /// <summary>Ramp the open transform over the frames. Ends with the session.</summary>
    [ObservableProperty]
    private bool _rampOverFrames;

    [ObservableProperty]
    private RampEase _rampOverFramesEase = RampEase.Linear;

    public IReadOnlyList<RampEase> RampEaseChoices { get; } = Enum.GetValues<RampEase>();

    /// <summary>Whether the open session can ramp at all — the ramp control shows only then.</summary>
    public bool RampAvailable => TransformActive && _transform.Filter is null && RampRange() is not null;

    /// <summary>The gizmo's box as parts, while it is a box; null in the other modes.</summary>
    private AffineParts? _rampBox;

    /// <summary>The box one gizmo change ago — the repaint covers where the ramp was too.</summary>
    private AffineParts? _rampBoxBefore;

    /// <summary>Each start position's share, for the range the session holds.</summary>
    private RampPlan? _rampPlan;

    private sealed record RampPlan(Layer Layer, int Start, int End, IReadOnlyDictionary<int, double> Shares);

    /// <summary>Whether the open preview and the commit ramp.</summary>
    private bool RampApplies =>
        RampOverFrames && TransformActive && _transform.Filter is null
        && _rampBox is { Mirrors: false } && RampPlanNow() is not null;

    /// <summary>
    /// The gizmo's decomposed box, handed over beside its matrix on every change;
    /// null when the gizmo is not a box (perspective, bands, cage).
    /// </summary>
    public void SetTransformBox(AffineParts? box)
    {
        _rampBoxBefore = _rampBox;
        _rampBox = box;
        if (RampOverFrames && box is not null && box != _rampSettledBox) ArmRampSettle();
        if (RampOverFrames && box is { Mirrors: true })
        {
            AiStatus = "A mirror cannot be ramped — it would pass through a flat line on the way. Turn the ramp off to mirror.";
        }
    }

    partial void OnRampOverFramesChanged(bool value)
    {
        if (value && !RampAvailable)
        {
            RampOverFrames = false;
            return;
        }
        _rampPlan = null;
        RepaintForRamp();
        if (value) SayRampAtPlayhead();
    }

    partial void OnRampOverFramesEaseChanged(RampEase value)
    {
        _rampPlan = null;
        RepaintForRamp();
        if (RampOverFrames) SayRampAtPlayhead();
    }

    /// <summary>
    /// One full repaint for a click on the ramp's controls — the shares change
    /// everywhere at once. A click, never a pointer move, so invariant 6's
    /// bounded-work rule (which is about the drag) is not what this pays.
    /// </summary>
    private void RepaintForRamp()
    {
        if (!TransformActive) return;
        _publish.InvalidateWholeCanvas();
        RequestSnapshot();
    }

    /// <summary>Session over: the ramp and its box go with it, as a gesture's scope does (B403).</summary>
    private void EndRamp()
    {
        _rampBox = null;
        _rampBoxBefore = null;
        _rampPlan = null;
        _rampSettleTimer?.Stop();
        _rampSettledBox = null;
        _rampSettledBefore = null;
        if (RampOverFrames) RampOverFrames = false;
        OnPropertyChanged(nameof(RampAvailable));
    }

    /// <summary>
    /// The run of cels a ramp covers: every frame of the active layer, or the
    /// marked cels when they are one unbroken run on one layer. Null otherwise.
    /// </summary>
    private (Layer Layer, int Start, int End)? RampRange()
    {
        switch (EffectiveTransformScope)
        {
            case TransformScope.ActiveLayerAllFrames when ActiveLayer is { Cels.Count: > 1 } layer:
                return (layer, 0, layer.Cels.Count - 1);
            case TransformScope.CelRange when CelRange is { } r && r.Layer >= 0 && r.Layer < Scene.Layers.Count
                                              && r.End > r.Start:
                return (Scene.Layers[r.Layer], r.Start, r.End);
            default:
                return null;
        }
    }

    private RampPlan? RampPlanNow()
    {
        if (_rampPlan is { } plan) return plan;
        if (RampRange() is not var (layer, start, end)) return null;
        var positions = new List<int>();
        for (var i = start; i <= end; i++)
        {
            if (StartOf(layer, i, start) is { } p) positions.Add(p);
        }
        if (positions.Count == 0) return null;
        return _rampPlan = new RampPlan(layer, start, end, Lightbox.Core.Geometry.TransformRamp.Shares(positions, RampOverFramesEase));
    }

    /// <summary>
    /// Where the drawing showing at <paramref name="index"/> starts showing,
    /// counted from the range's start — a drawing held into the range from
    /// before it starts there. Null over an empty cel.
    /// </summary>
    private static int? StartOf(Layer layer, int index, int rangeStart)
    {
        var key = ExposureSheet.KeyIndexAtOrBefore(layer, index);
        if (key < 0) return null;
        return Math.Max(key, rangeStart);
    }

    /// <summary>The share of the ramp the drawing showing at this cel gets.</summary>
    private double RampShareAt(Layer layer, int index)
    {
        if (RampPlanNow() is not { } plan || !ReferenceEquals(plan.Layer, layer)) return 1;
        // Outside the range nothing changes — not even a hold of the last
        // drawing running on past the end, which the commit keys as it was.
        if (index < plan.Start || index > plan.End) return 0;
        if (StartOf(layer, index, plan.Start) is not { } p || p > plan.End) return 0;
        return plan.Shares.TryGetValue(p, out var share) ? share : 0;
    }

    private static SKMatrix MatrixOf(AffineParts p)
    {
        var m = SKMatrix.CreateTranslation((float)-p.PivotX, (float)-p.PivotY);
        m = m.PostConcat(SKMatrix.CreateScale((float)p.ScaleX, (float)p.ScaleY));
        m = m.PostConcat(SKMatrix.CreateRotation((float)p.Angle));
        return m.PostConcat(SKMatrix.CreateTranslation((float)(p.PivotX + p.OffsetX), (float)(p.PivotY + p.OffsetY)));
    }

    /// <summary>
    /// The preview matrix for one drawing at one cel — the builder's view of
    /// the ramp. Null when the ramp is off, so the single matrix stands.
    /// </summary>
    private SKMatrix? RampPreviewAt(Layer layer, int index) =>
        RampApplies && _rampBox is { } box ? OnSurface(MatrixOf(box.At(RampShareAt(layer, index)))) : null;

    private Func<Layer, int, SKMatrix?>? _passRampPreview;


    // ---- near live, rest on pause (Q216, the owner's pick for the ghosts' cost) ----

    /// <summary>The box as it was at the last pause; the far ghosts show its shares.</summary>
    private AffineParts? _rampSettledBox;

    /// <summary>The settled box before the latest settle — the repaint covers where they were.</summary>
    private AffineParts? _rampSettledBefore;

    /// <summary>How long the pen has to rest before the far ghosts catch up.</summary>
    internal static readonly TimeSpan RampSettleDelay = TimeSpan.FromMilliseconds(120);

    private Avalonia.Threading.DispatcherTimer? _rampSettleTimer;

    /// <summary>Whether a box change is waiting for the pen to rest.</summary>
    internal bool RampSettlePending => _rampSettleTimer?.IsEnabled == true;

    private void ArmRampSettle()
    {
        _rampSettleTimer ??= new Avalonia.Threading.DispatcherTimer(RampSettleDelay, Avalonia.Threading.DispatcherPriority.Background, (_, _) => SettleRamp());
        _rampSettleTimer.Stop();
        _rampSettleTimer.Start();
    }

    /// <summary>
    /// The pen has rested: bring the far ghosts to the box as it is now, in one
    /// repaint. Called by the pause timer; tests call it directly.
    /// </summary>
    internal void SettleRamp()
    {
        _rampSettleTimer?.Stop();
        if (!RampApplies || _rampBox is not { } box || _rampSettledBox == box) return;
        _rampSettledBefore = _rampSettledBox;
        _rampSettledBox = box;
        if (RampDirtyRegion() is { } dirty) _publish.MarkDirty(dirty);
        else _publish.InvalidateWholeCanvas();
        RequestSnapshot();
    }

    /// <summary>The far ghosts' matrix: the settled box's share, or no move before the first pause.</summary>
    private SKMatrix? RampSettledPreviewAt(Layer layer, int index) =>
        _rampSettledBox is { } settled ? OnSurface(MatrixOf(settled.At(RampShareAt(layer, index)))) : SKMatrix.Identity;

    private Func<Layer, int, SKMatrix?>? _passRampSettledPreview;

    /// <summary>
    /// The far ghosts composited once into one document-sized bitmap, each
    /// through its own settled matrix — reused for every event until the next
    /// pause changes them.
    /// </summary>
    private SKBitmap? RampFarSheetFor(Layer layer, IReadOnlyList<ScenePassBuilder.PassSpec> far) =>
        GhostSheetFor(layer, far, keepMatrices: true);

    private Func<Layer, IReadOnlyList<ScenePassBuilder.PassSpec>, SKBitmap?>? _passRampFarSheet;

    /// <summary>
    /// The doc-space region a ramped preview step changes, or null when the ramp
    /// is off.
    /// </summary>
    /// <remarks>
    /// The plain rule — old box through the old matrix, unioned with it through
    /// the new — is not enough here: a drawing part-way along a diagonal move,
    /// or part-way round a turn, stands outside both. So the session's bounds go
    /// through every share a drawing is actually given, before and after. One
    /// rectangle map per distinct share, per event: bounded, and never the
    /// whole canvas (invariant 6).
    /// </remarks>
    internal SKRectI? RampDirtyRegion()
    {
        var before = _rampBoxBefore;
        if (!RampApplies || _rampBox is not { } now || RampPlanNow() is not { } plan) return null;
        if (_transform.MovingBounds is not { } bounds) return null;
        var region = bounds;
        foreach (var share in plan.Shares.Values.Distinct())
        {
            region.Union(MatrixOf(now.At(share)).MapRect(bounds));
            if (before is { } b) region.Union(MatrixOf(b.At(share)).MapRect(bounds));
            // The far ghosts stand at the settled box, and a settle moves them.
            if (_rampSettledBox is { } s) region.Union(MatrixOf(s.At(share)).MapRect(bounds));
            if (_rampSettledBefore is { } sb) region.Union(MatrixOf(sb.At(share)).MapRect(bounds));
        }
        region.Inflate(2, 2);
        // Worked out where the boxes are, in stroke coordinates; repainted on the surface (B516).
        return OnSurface(SKRectI.Ceiling(region));
    }

    private void SayRampAtPlayhead()
    {
        if (RampPlanNow() is not { } plan) return;
        var share = RampShareAt(plan.Layer, CurrentFrameIndex);
        AiStatus = $"Ramp over frames {plan.Start + 1}–{plan.End + 1}: the box is the last drawing; " +
                   $"this one gets {share:P0}.";
    }

    /// <summary>
    /// The whole drawing under a new id: anchors, collision shapes, the timing
    /// chart, correctives and provenance included, because the copy stands in
    /// for the drawing at that place and an export reads all of them.
    /// </summary>
    /// <remarks>
    /// Not <c>KeyedCopyOf</c>, which a held cel uses and which keeps strokes,
    /// pixels and placements only. Stroke ids are kept, as <see cref="Frame.Clone"/>
    /// keeps them, because a corrective names its strokes by id. The checkpoint
    /// is dropped: it is a render of the old strokes, and derived.
    /// </remarks>
    internal static Frame RampCopyOf(Frame drawing)
    {
        var copy = drawing.Clone();
        copy.Id = Ids.NewId("f");
        copy.Checkpoint = null;
        return copy;
    }

    /// <summary>
    /// Apply the ramp: each drawing in the range through its own share of the
    /// box, reused drawings split into copies first, as one undo step.
    /// </summary>
    private void CommitTransformRamp(AffineParts box)
    {
        using var perf = PerfLog.Begin("transform.commit.ramp");
        if (RampPlanNow() is not { } plan) return;
        var layer = plan.Layer;

        // Which drawing each start position transforms, and which of them must
        // become copies. Positions with no share change nothing and are left
        // alone — the first drawing, and one held in from before the range.
        var jobs = new List<(int Position, Frame Original, AffineParts Parts)>();
        foreach (var (position, share) in plan.Shares.OrderBy(kv => kv.Key))
        {
            if (share <= 0) continue;
            if (ExposureSheet.FrameAtExactIndex(layer, position) is not { } frame) continue;
            jobs.Add((position, frame, box.At(share)));
        }
        if (jobs.Count == 0)
        {
            CancelTransform();
            AiStatus = "Nothing to ramp: the range holds one drawing from its first frame, which gets none of the transform.";
            return;
        }
        var copyAt = new HashSet<int>();
        var keptOriginal = new HashSet<string>();
        int? trailingKey = null;
        var afterEnd = plan.End + 1;
        bool HeldPastTheEnd(int position) =>
            afterEnd < layer.Cels.Count && layer.Cels[afterEnd].Frame is null
            && ExposureSheet.KeyIndexAtOrBefore(layer, afterEnd) == position;
        foreach (var (position, frame, _) in jobs)
        {
            var outside = false;
            for (var k = 0; k < layer.Cels.Count && !outside; k++)
            {
                if ((k < plan.Start || k > plan.End) && ReferenceEquals(layer.Cels[k].Frame, frame)) outside = true;
            }
            // Within the range, the first place a shared drawing stands also
            // counts as a reference — it keeps the original, and a later share
            // of it gets a copy. A place with no share is that first place.
            var firstInRange = Enumerable.Range(plan.Start, plan.End - plan.Start + 1)
                .First(k => ReferenceEquals(layer.Cels[k].Frame, frame));
            var heldByAZeroShare = firstInRange < position;
            // The last drawing can be held on past the range's end. Those
            // frames are outside the ramp, so they keep the drawing as it was:
            // the range gets a copy and the first frame after it is keyed with
            // the original (the adversary's trailing-hold case).
            if (HeldPastTheEnd(position)) trailingKey = position;
            if (outside || heldByAZeroShare || trailingKey == position || !keptOriginal.Add(frame.Id)) copyAt.Add(position);
        }

        // B381: the pose is resolved from the drawings as they are now, before
        // any copy exists — a copy is the same drawing, so it travels the same
        // way. At the drawing's own position, not the playhead: that is where
        // its ghost was posed while the box was dragged (adversary, claim 6).
        var movers = jobs.ConvertAll(j =>
            Skinning.PoseSpaceMover(Doc, j.Original, j.Position, _cache.Rig, j.Parts.Map()));
        var copies = jobs.ConvertAll(j => copyAt.Contains(j.Position) ? RampCopyOf(j.Original) : null);

        _transform.ClearPreview();
        _transform.ClearBands();
        foreach (var j in jobs) InvalidateFrameRender(j.Original.Id);

        var travels = new List<ClipTravel>(jobs.Count);
        _confirmingTransform = true;
        try
        {
            _editor.Perform(doc =>
            {
                for (var i = 0; i < jobs.Count; i++)
                {
                    var (position, original, parts) = jobs[i];
                    var target = original;
                    if (copies[i] is { } copy)
                    {
                        layer.Cels[position].Frame = copy;
                        target = copy;
                        if (trailingKey == position) layer.Cels[afterEnd].Frame = original;
                    }
                    var map = parts.Map();
                    var travel = new ClipTravel(map);
                    travels.Add(travel);
                    TransformOps.TransformFrame(target, map, parts.SizeScale, null, travel.Carry, movers[i]);
                    if (target is Frame { PngBase64.Length: > 0 } painted) ResampleBaseline(painted, MatrixOf(parts));
                    StrokeGroups.ResamplePixels(target.Strokes, held => ResampleBaseline(held, MatrixOf(parts)));
                }
                foreach (var travel in travels)
                {
                    foreach (var (id, region) in travel.Used) doc.ClipRegions.TryAdd(id, region);
                }
            },
            touchedFrames: [.. jobs.Select(j => j.Original.Id), .. copies.Where(c => c is not null).Select(c => c!.Id)]);
        }
        finally
        {
            _confirmingTransform = false;
        }
        EndTransformSession();
        var made = copyAt.Count;
        AiStatus = $"Ramped {jobs.Count} drawing{(jobs.Count == 1 ? "" : "s")} over frames {plan.Start + 1}–{plan.End + 1}"
                   + (made > 0 ? $", making {made} cop{(made == 1 ? "y" : "ies")} of drawings shown in more than one place." : ".");
    }
}
