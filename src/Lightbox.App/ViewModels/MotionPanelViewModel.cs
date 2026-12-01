using CommunityToolkit.Mvvm.ComponentModel;
using Lightbox.Core.Documents;
using Lightbox.Core.Inbetween;

namespace Lightbox.App.ViewModels;

/// <summary>An ease as the panel names it — the timeline ladder's words, not the enum's.</summary>
public sealed record EaseOption(Easing Ease, string Label)
{
    public static IReadOnlyList<EaseOption> All { get; } =
    [
        new(Easing.Linear, "Linear"),
        new(Easing.EaseIn, "Ease in"),
        new(Easing.EaseOut, "Ease out"),
        new(Easing.EaseInOut, "Ease in-out"),
        new(Easing.Hold, "Hold"),
    ];

    public static EaseOption Of(Easing ease) => All.First(o => o.Ease == ease);
}

/// <summary>
/// One keyable channel of the active layer in the Motion docker: its value at
/// the playhead, whether a key sits there, and that key's ease.
/// </summary>
/// <remarks>
/// <b>Typing a value keys the channel at the playhead</b> — the field is the
/// keying gesture, as the camera's inspector is. Only that channel: a move keys
/// no fade (Q305 answer 5).
/// </remarks>
public sealed class MotionChannelRow(MotionPanelViewModel panel, LayerChannel channel) : ObservableObject
{
    public LayerChannel Channel => channel;

    public string Label => channel switch
    {
        LayerChannel.Opacity => "Opacity %",
        LayerChannel.X => "X",
        LayerChannel.Y => "Y",
        LayerChannel.Rotation => "Rotation°",
        LayerChannel.ScaleX => "Scale X %",
        LayerChannel.ScaleY => "Scale Y %",
        _ => channel.ToString(),
    };

    /// <summary>The step a spinner takes: a percent, a pixel or a degree.</summary>
    public double Increment => 1;

    /// <summary>The channel's value at the playhead, in the units the label says.</summary>
    public double Value
    {
        get => panel.ValueOf(channel);
        set => panel.KeyValue(channel, value);
    }

    /// <summary>Whether this channel holds keys anywhere.</summary>
    public bool IsAnimated => panel.IsAnimated(channel);

    /// <summary>A key on this channel at the playhead. Setting it keys the value shown; clearing it removes the key.</summary>
    public bool IsKeyedHere
    {
        get => panel.IsKeyedHere(channel);
        set => panel.SetKeyedHere(channel, value);
    }

    /// <summary>The ease of the key here, out to the next one — or nothing when there is no key here.</summary>
    public EaseOption? Ease
    {
        get => panel.EaseHere(channel) is { } ease ? EaseOption.Of(ease) : null;
        set
        {
            if (value is not null) panel.SetEaseHere(channel, value.Ease);
        }
    }

    public static IReadOnlyList<EaseOption> Eases => EaseOption.All;

    internal void Refresh()
    {
        OnPropertyChanged(nameof(Value));
        OnPropertyChanged(nameof(IsAnimated));
        OnPropertyChanged(nameof(IsKeyedHere));
        OnPropertyChanged(nameof(Ease));
    }
}

/// <summary>
/// The Motion docker (Q305 answers 7 and 8): the active layer's opacity and
/// transform at the playhead, each a field that keys its own channel there,
/// plus the pivot it turns and scales about.
/// </summary>
/// <remarks>
/// <para>
/// <b>A projection of the record.</b> Every getter re-reads the layer at the
/// playhead, and every write goes through the view model's editor as one undo
/// step, so an undo, a frame change or a layer switch needs only a refresh.
/// </para>
/// <para>
/// <b>Absent until asked for.</b> The docker is in no default layout, and a
/// layer nobody keys writes nothing: opening the panel and reading it changes
/// no file.
/// </para>
/// </remarks>
public sealed class MotionPanelViewModel : ObservableObject
{
    private readonly MainViewModel _vm;

    public MotionPanelViewModel(MainViewModel vm)
    {
        _vm = vm;
        Channels = [.. Enum.GetValues<LayerChannel>().Select(c => new MotionChannelRow(this, c))];
    }

    public IReadOnlyList<MotionChannelRow> Channels { get; }

    private Layer? Layer => _vm.MotionLayer;

    private int Frame => _vm.CurrentFrameIndex;

    public string Title => Layer is { } l ? $"{l.Name} · frame {Frame + 1}" : "No layer";

    /// <summary>Whether the layer has any key at all — the sentence under the fields changes with it.</summary>
    public bool IsKeyed => Layer?.Motion is { IsKeyed: true };

    public string Hint => IsKeyed
        ? "Typing a value keys it here; a ticked box is a key on this frame. While opacity is keyed, the Layers slider keys it too."
        : "Nothing on this layer moves yet. Type a value to key it on this frame.";

    /// <summary>
    /// The pivot, or blank until placed (adversary, on review): a field showing
    /// 0 for "not placed" would place it on the corner the first time the
    /// control echoed its own value back.
    /// </summary>
    public double? PivotX
    {
        get => Layer?.Motion?.PivotX;
        set => SetPivot(value, null);
    }

    /// <inheritdoc cref="PivotX"/>
    public double? PivotY
    {
        get => Layer?.Motion?.PivotY;
        set => SetPivot(null, value);
    }

    // ---- reading ------------------------------------------------------------------

    internal double ValueOf(LayerChannel channel)
    {
        if (Layer is not { } layer) return 0;
        var at = LayerMotionOps.At(layer, Frame);
        return channel switch
        {
            LayerChannel.Opacity => Math.Round(at.Opacity * 100, 3),
            LayerChannel.X => at.X,
            LayerChannel.Y => at.Y,
            LayerChannel.Rotation => at.RotationDeg,
            LayerChannel.ScaleX => Math.Round(at.ScaleX * 100, 3),
            LayerChannel.ScaleY => Math.Round(at.ScaleY * 100, 3),
            _ => 0,
        };
    }

    internal bool IsAnimated(LayerChannel channel) =>
        Layer?.Motion is { } m && LayerMotionOps.Get(m, channel) is { IsAnimated: true };

    internal bool IsKeyedHere(LayerChannel channel) =>
        Layer is { } layer && LayerMotionOps.HasKey(layer, channel, Frame);

    internal Easing? EaseHere(LayerChannel channel) =>
        Layer is { } layer ? LayerMotionOps.EaseAt(layer, channel, Frame) : null;

    /// <summary>The record's units from the field's: percentages are fractions on the layer.</summary>
    private static double Stored(LayerChannel channel, double shown) => channel switch
    {
        LayerChannel.Opacity or LayerChannel.ScaleX or LayerChannel.ScaleY => shown / 100.0,
        _ => shown,
    };

    // ---- writing ------------------------------------------------------------------

    internal void KeyValue(LayerChannel channel, double shown)
    {
        if (Layer is not { } layer || !double.IsFinite(shown)) return;
        var value = Stored(channel, shown);
        var ease = LayerMotionOps.EaseAt(layer, channel, Frame) ?? LayerMotionOps.DefaultEase(channel);
        var frame = Frame;
        _vm.EditLayerMotion(layer, $"Key {Label(channel)}", l =>
        {
            _vm.SeedPivot(l, channel, frame);
            LayerMotionOps.SetKey(l, channel, frame, value, ease);
        });
    }

    internal void SetKeyedHere(LayerChannel channel, bool keyed)
    {
        if (Layer is not { } layer || keyed == IsKeyedHere(channel)) return;
        if (keyed)
        {
            KeyValue(channel, ValueOf(channel));
            return;
        }
        _vm.EditLayerMotion(layer, $"Clear {Label(channel)} key", l => LayerMotionOps.ClearKey(l, channel, Frame));
    }

    internal void SetEaseHere(LayerChannel channel, Easing ease)
    {
        if (Layer is not { } layer || EaseHere(channel) is not { } current || current == ease) return;
        _vm.EditLayerMotion(layer, "Change key ease", l => LayerMotionOps.SetEase(l, channel, Frame, ease));
    }

    private void SetPivot(double? x, double? y)
    {
        if (Layer is not { } layer || (x is null && y is null)) return;
        if (x is { } vx && !double.IsFinite(vx) || y is { } vy && !double.IsFinite(vy)) return;
        if ((x is null || x == PivotX) && (y is null || y == PivotY)) return;
        var frame = Frame;
        _vm.EditLayerMotion(layer, "Move pivot", l =>
        {
            // Placing one coordinate places the pivot: the other starts where
            // a first turn would have put it, on the drawing's middle.
            _vm.SeedPivot(l, LayerChannel.Rotation, frame);
            var m = l.Motion!;
            if (x is { } px) m.PivotX = LayerMotionOps.BoundPivot(px);
            if (y is { } py) m.PivotY = LayerMotionOps.BoundPivot(py);
        });
    }

    private static string Label(LayerChannel channel) => channel switch
    {
        LayerChannel.ScaleX => "scale X",
        LayerChannel.ScaleY => "scale Y",
        _ => channel.ToString().ToLowerInvariant(),
    };

    /// <summary>Re-read everything: after an edit, an undo, a frame change or a layer switch.</summary>
    internal void Refresh()
    {
        foreach (var row in Channels) row.Refresh();
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(IsKeyed));
        OnPropertyChanged(nameof(Hint));
        OnPropertyChanged(nameof(PivotX));
        OnPropertyChanged(nameof(PivotY));
    }
}
