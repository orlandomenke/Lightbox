using System.Text.Json;
using System.Text.Json.Serialization;
using Lightbox.Core.Effects;
using Lightbox.Core.Inbetween;

namespace Lightbox.Core.Documents;

/// <summary>The keyable channels of a layer's <see cref="LayerMotion"/>.</summary>
public enum LayerChannel
{
    Opacity,
    X,
    Y,
    Rotation,
    ScaleX,
    ScaleY,
}

/// <summary>
/// Keys on a layer's opacity and transform (Q305): a fade, a slide, a turn or a
/// squash, tweened between keys rather than drawn on every frame.
/// </summary>
/// <remarks>
/// <para>
/// <b>One keyed value per channel, on the shared <see cref="EffectParam"/></b>
/// (Q305 answer 5). Channels key independently — keying opacity pins no position
/// — which is also how Krita keys them, so an import maps rather than merges.
/// The eases are the ones effects, the camera and the inbetweener already use.
/// </para>
/// <para>
/// <b>Absent unless used.</b> <see cref="Layer.Motion"/> is null on a layer
/// nobody keyed, each channel is null until keyed, and clearing the last key
/// puts the layer back to null (<see cref="LayerMotionOps.ClearKey"/>), so a
/// document that never keys a layer is byte-identical to one from before this.
/// </para>
/// <para>
/// <b>It never moves a stroke.</b> Like the camera, the transform decides where a
/// layer's pixels are drawn, not where its marks are recorded: strokes stay in
/// the layer's own space (invariant 1) and are never multiplied (invariant 7),
/// so a keyed move re-renders the same dabs, scatter and all.
/// </para>
/// </remarks>
public sealed class LayerMotion
{
    /// <summary>Keys a newer build wrote that this one does not know (Q230).</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Unknown { get; set; }

    /// <summary>
    /// Keyed opacity, 0–1. While it has keys it replaces <see cref="Layer.Opacity"/>;
    /// without keys the layer's own opacity is read.
    /// </summary>
    public EffectParam? Opacity { get; set; }

    /// <summary>Offset in document pixels, applied after the turn and scale.</summary>
    public EffectParam? X { get; set; }

    /// <inheritdoc cref="X"/>
    public EffectParam? Y { get; set; }

    /// <summary>Turn about the pivot, in degrees, clockwise on screen.</summary>
    public EffectParam? Rotation { get; set; }

    /// <summary>Scale about the pivot; 1 is at rest.</summary>
    public EffectParam? ScaleX { get; set; }

    /// <inheritdoc cref="ScaleX"/>
    public EffectParam? ScaleY { get; set; }

    /// <summary>The point the layer turns and scales about, in document pixels.</summary>
    public double PivotX { get; set; }

    /// <inheritdoc cref="PivotX"/>
    public double PivotY { get; set; }

    /// <summary>Whether any channel holds a key. Derived; never serialized.</summary>
    [JsonIgnore]
    public bool IsKeyed =>
        Opacity is { IsAnimated: true } || X is { IsAnimated: true } || Y is { IsAnimated: true }
        || Rotation is { IsAnimated: true } || ScaleX is { IsAnimated: true } || ScaleY is { IsAnimated: true };

    public LayerMotion Clone() => new()
    {
        Unknown = Unknown,
        Opacity = Opacity?.Clone(),
        X = X?.Clone(),
        Y = Y?.Clone(),
        Rotation = Rotation?.Clone(),
        ScaleX = ScaleX?.Clone(),
        ScaleY = ScaleY?.Clone(),
        PivotX = PivotX,
        PivotY = PivotY,
    };
}

/// <summary>
/// Where and how strongly a layer is drawn on one frame: its keyed values
/// evaluated, and the affine map from the layer's own space to the document.
/// </summary>
public sealed record LayerPlacement(
    double Opacity, double X, double Y, double RotationDeg,
    double ScaleX, double ScaleY, double PivotX, double PivotY)
{
    /// <summary>
    /// The affine map as six numbers, row-major:
    /// <c>x' = m[0]x + m[1]y + m[2]</c>, <c>y' = m[3]x + m[4]y + m[5]</c>.
    /// </summary>
    [JsonIgnore]
    public double[] Matrix
    {
        get
        {
            var rad = RotationDeg * Math.PI / 180.0;
            var cos = Math.Cos(rad);
            var sin = Math.Sin(rad);
            var a = cos * ScaleX;
            var b = -sin * ScaleY;
            var c = sin * ScaleX;
            var d = cos * ScaleY;
            return
            [
                a, b, PivotX + X - a * PivotX - b * PivotY,
                c, d, PivotY + Y - c * PivotX - d * PivotY,
            ];
        }
    }

    /// <summary>Whether the layer's pixels land anywhere other than where they were drawn.</summary>
    [JsonIgnore]
    public bool MovesPixels => X != 0 || Y != 0 || RotationDeg % 360 != 0 || ScaleX != 1 || ScaleY != 1;

    /// <summary>A point in the layer's own space, in document space.</summary>
    public (double X, double Y) Map(double x, double y)
    {
        if (!MovesPixels) return (x, y);
        var m = Matrix;
        return (m[0] * x + m[1] * y + m[2], m[3] * x + m[4] * y + m[5]);
    }

    /// <summary>
    /// A document point in the layer's own space — where a pen over the canvas
    /// lands on the layer. False when the layer is scaled flat and no point of
    /// it is under the pen.
    /// </summary>
    public bool TryInverse(double x, double y, out double layerX, out double layerY)
    {
        if (!MovesPixels)
        {
            (layerX, layerY) = (x, y);
            return true;
        }

        var m = Matrix;
        var det = m[0] * m[4] - m[1] * m[3];
        if (Math.Abs(det) < 1e-12 || !double.IsFinite(det))
        {
            (layerX, layerY) = (double.NaN, double.NaN);
            return false;
        }

        var dx = x - m[2];
        var dy = y - m[5];
        layerX = (m[4] * dx - m[1] * dy) / det;
        layerY = (-m[3] * dx + m[0] * dy) / det;
        return true;
    }
}

/// <summary>Reading and keying a layer's <see cref="LayerMotion"/>.</summary>
public static class LayerMotionOps
{
    /// <summary>The layer's opacity on a frame: its keys when it has some, else its own.</summary>
    public static double OpacityAt(Layer layer, int frame) =>
        layer.Motion?.Opacity is { IsAnimated: true } keyed
            ? Math.Clamp(keyed.At(frame), 0, 1)
            : layer.Opacity;

    /// <summary>Every channel evaluated on a frame. At rest for a layer nobody keyed.</summary>
    public static LayerPlacement At(Layer layer, int frame)
    {
        var m = layer.Motion;
        if (m is null) return new LayerPlacement(layer.Opacity, 0, 0, 0, 1, 1, 0, 0);
        return new LayerPlacement(
            OpacityAt(layer, frame),
            m.X?.At(frame) ?? 0,
            m.Y?.At(frame) ?? 0,
            m.Rotation?.At(frame) ?? 0,
            m.ScaleX?.At(frame) ?? 1,
            m.ScaleY?.At(frame) ?? 1,
            m.PivotX,
            m.PivotY);
    }

    /// <summary>Whether the layer is drawn anywhere other than where it was drawn, on this frame.</summary>
    public static bool MovesPixels(Layer layer, int frame) =>
        layer.Motion is { } m && (m.X ?? m.Y ?? m.Rotation ?? m.ScaleX ?? m.ScaleY) is not null
        && At(layer, frame).MovesPixels;

    /// <summary>Set a key, replacing any on that channel at that frame.</summary>
    public static void SetKey(Layer layer, LayerChannel channel, int frame, double value,
        Easing ease = Easing.EaseInOut)
    {
        if (channel == LayerChannel.Opacity) value = Math.Clamp(value, 0, 1);
        var motion = layer.Motion ??= new LayerMotion();
        var param = Get(motion, channel) ?? new EffectParam(Rest(layer, channel));
        Set(motion, channel, param);
        param.Keys ??= [];
        param.Keys.RemoveAll(k => k.Frame == frame);
        param.Keys.Add(new EffectKey { Frame = frame, Value = value, Ease = ease });
        param.Keys.Sort((a, b) => a.Frame.CompareTo(b.Frame));
    }

    /// <summary>
    /// Remove a key. A channel left with none goes back to null, and a layer
    /// left with no keyed channel and its pivot at the origin goes back to no
    /// motion at all. Opacity keeps the value it had at that frame.
    /// </summary>
    public static bool ClearKey(Layer layer, LayerChannel channel, int frame)
    {
        if (layer.Motion is not { } motion || Get(motion, channel) is not { Keys: { } keys } param) return false;
        var removed = keys.FindAll(k => k.Frame == frame);
        if (removed.Count == 0) return false;
        keys.RemoveAll(k => k.Frame == frame);

        if (keys.Count == 0)
        {
            if (channel == LayerChannel.Opacity) layer.Opacity = Math.Clamp(removed[^1].Value, 0, 1);
            Set(motion, channel, null);
        }

        Tidy(layer);
        return true;
    }

    /// <summary>The ease of the key on a channel at a frame, or null when there is none.</summary>
    public static Easing? EaseAt(Layer layer, LayerChannel channel, int frame) =>
        layer.Motion is { } m && Get(m, channel)?.Keys?.Find(k => k.Frame == frame) is { } key ? key.Ease : null;

    /// <summary>Change the ease of an existing key. False when there is no key there.</summary>
    public static bool SetEase(Layer layer, LayerChannel channel, int frame, Easing ease)
    {
        if (layer.Motion is not { } m || Get(m, channel)?.Keys?.Find(k => k.Frame == frame) is not { } key)
            return false;
        key.Ease = ease;
        return true;
    }

    /// <summary>Every frame that holds a key on any channel, ascending.</summary>
    public static IReadOnlyList<int> KeyedFrames(Layer layer)
    {
        if (layer.Motion is not { } m) return [];
        var frames = new SortedSet<int>();
        foreach (var channel in Enum.GetValues<LayerChannel>())
            if (Get(m, channel)?.Keys is { } keys)
                foreach (var k in keys) frames.Add(k.Frame);
        return [.. frames];
    }

    /// <summary>Whether a channel has a key on this frame.</summary>
    public static bool HasKey(Layer layer, LayerChannel channel, int frame) =>
        layer.Motion is { } m && Get(m, channel)?.Keys?.Exists(k => k.Frame == frame) == true;

    /// <summary>
    /// Whether two layers are placed alike on every frame: the same transform
    /// keys and pivot, or neither keyed. Opacity is not compared — see
    /// <see cref="WhyNotMergeable"/>.
    /// </summary>
    public static bool SamePlacement(Layer a, Layer b)
    {
        static string Of(Layer l) => l.Motion is not { } m || (m.X ?? m.Y ?? m.Rotation ?? m.ScaleX ?? m.ScaleY) is null
            ? ""
            : JsonSerializer.Serialize(new { m.X, m.Y, m.Rotation, m.ScaleX, m.ScaleY, m.PivotX, m.PivotY });
        return Of(a) == Of(b);
    }

    /// <summary>
    /// Why merging <paramref name="upper"/> into <paramref name="lower"/> would
    /// misplace or misfade it, or null when it would not. A merged drawing has
    /// one placement and the lower layer's opacity, so the upper layer's keys
    /// must already be the lower's, and its opacity must not be keyed.
    /// </summary>
    public static string? WhyNotMergeable(Layer upper, Layer lower)
    {
        if (upper.Motion?.Opacity is { IsAnimated: true })
            return $"“{upper.Name}” has its opacity keyed, and a merged drawing cannot fade on its own.";
        if (!SamePlacement(upper, lower))
            return $"“{upper.Name}” and “{lower.Name}” are moved by different keys; merged, every frame would take one of them.";
        return null;
    }

    /// <summary>The keyed value of one channel, or null when the channel is not keyed.</summary>
    public static EffectParam? Get(LayerMotion motion, LayerChannel channel) => channel switch
    {
        LayerChannel.Opacity => motion.Opacity,
        LayerChannel.X => motion.X,
        LayerChannel.Y => motion.Y,
        LayerChannel.Rotation => motion.Rotation,
        LayerChannel.ScaleX => motion.ScaleX,
        LayerChannel.ScaleY => motion.ScaleY,
        _ => throw new ArgumentOutOfRangeException(nameof(channel)),
    };

    static EffectParam? Set(LayerMotion motion, LayerChannel channel, EffectParam? value)
    {
        switch (channel)
        {
            case LayerChannel.Opacity: motion.Opacity = value; break;
            case LayerChannel.X: motion.X = value; break;
            case LayerChannel.Y: motion.Y = value; break;
            case LayerChannel.Rotation: motion.Rotation = value; break;
            case LayerChannel.ScaleX: motion.ScaleX = value; break;
            case LayerChannel.ScaleY: motion.ScaleY = value; break;
        }
        return value;
    }

    static double Rest(Layer layer, LayerChannel channel) => channel switch
    {
        LayerChannel.Opacity => layer.Opacity,
        LayerChannel.ScaleX or LayerChannel.ScaleY => 1,
        _ => 0,
    };

    static void Tidy(Layer layer)
    {
        if (layer.Motion is { } m && !m.IsKeyed && m.PivotX == 0 && m.PivotY == 0 && m.Unknown is null
            && m.Opacity is null && m.X is null && m.Y is null && m.Rotation is null
            && m.ScaleX is null && m.ScaleY is null)
            layer.Motion = null;
    }
}
