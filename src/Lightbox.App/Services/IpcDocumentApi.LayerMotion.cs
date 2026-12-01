using Lightbox.Core.Documents;
using Lightbox.Core.Inbetween;

namespace Lightbox.App.Services;

/// <summary>
/// A layer's opacity and transform keys over MCP (Q305): set one channel's key,
/// clear keys, place the pivot, and read back what is keyed. Every write is one
/// undo step through the view model's own path, the one the Motion docker uses.
/// </summary>
public sealed partial class IpcDocumentApi
{
    private sealed class LayerKeyRef
    {
        public int FrameIndex { get; set; }
        public string? LayerId { get; set; }
        public string? Channel { get; set; }
        public double Value { get; set; }
        public string? Ease { get; set; }
    }

    private sealed class LayerPivotRef
    {
        public string? LayerId { get; set; }
        public double X { get; set; }
        public double Y { get; set; }
    }

    private static readonly string ChannelNames = "opacity, x, y, rotation, scaleX or scaleY";

    private static LayerChannel? ChannelOf(string? name) => name?.Trim().ToLowerInvariant() switch
    {
        "opacity" => LayerChannel.Opacity,
        "x" => LayerChannel.X,
        "y" => LayerChannel.Y,
        "rotation" => LayerChannel.Rotation,
        "scalex" => LayerChannel.ScaleX,
        "scaley" => LayerChannel.ScaleY,
        _ => null,
    };

    private static Easing? EaseOf(string? name, LayerChannel channel) => name?.Trim().ToLowerInvariant() switch
    {
        null or "" => LayerMotionOps.DefaultEase(channel),
        "linear" => Easing.Linear,
        "easein" or "ease_in" or "ease-in" => Easing.EaseIn,
        "easeout" or "ease_out" or "ease-out" => Easing.EaseOut,
        "easeinout" or "ease_in_out" or "ease-in-out" => Easing.EaseInOut,
        "hold" => Easing.Hold,
        _ => null,
    };

    private static string NameOf(LayerChannel channel) => channel switch
    {
        LayerChannel.ScaleX => "scaleX",
        LayerChannel.ScaleY => "scaleY",
        _ => channel.ToString().ToLowerInvariant(),
    };

    private static string NameOf(Easing ease) => ease switch
    {
        Easing.EaseIn => "easeIn",
        Easing.EaseOut => "easeOut",
        Easing.EaseInOut => "easeInOut",
        _ => ease.ToString().ToLowerInvariant(),
    };

    /// <summary>
    /// Why the view model refused the edit, in its own words — hidden, locked,
    /// or in a locked folder — so the agent learns what to change rather than
    /// that something did not happen (G12 review).
    /// </summary>
    private string Refusal(Layer layer) =>
        string.IsNullOrWhiteSpace(Vm.AiStatus) ? $"Layer \"{layer.Name}\" cannot be edited." : Vm.AiStatus;

    private IpcProtocol.Response SetLayerKey(IpcProtocol.Request request)
    {
        var p = Payload<LayerKeyRef>(request);
        var layer = ResolveLayer(p.LayerId);
        if (p.FrameIndex < 0) return IpcProtocol.Response.Fail("frameIndex must be 0 or greater.");
        if (ChannelOf(p.Channel) is not { } channel)
            return IpcProtocol.Response.Fail($"Unknown channel \"{p.Channel}\" — use {ChannelNames}.");
        if (EaseOf(p.Ease, channel) is not { } ease)
            return IpcProtocol.Response.Fail(
                $"Unknown ease \"{p.Ease}\" — use linear, easeIn, easeOut, easeInOut or hold.");
        if (!double.IsFinite(p.Value)) return IpcProtocol.Response.Fail("value must be a finite number.");
        if (channel is LayerChannel.ScaleX or LayerChannel.ScaleY
            && (Math.Abs(p.Value) < LayerMotionOps.MinScale || Math.Abs(p.Value) > LayerMotionOps.MaxScale))
            return IpcProtocol.Response.Fail(
                $"scale must be between {LayerMotionOps.MinScale} and {LayerMotionOps.MaxScale} in size (negative mirrors). "
                + "Scale is a factor: 1 is at rest, 0.5 is half size.");
        if (channel is LayerChannel.X or LayerChannel.Y or LayerChannel.Rotation && Math.Abs(p.Value) > LayerMotionOps.MaxPlace)
            return IpcProtocol.Response.Fail($"{NameOf(channel)} must be within plus or minus {LayerMotionOps.MaxPlace:0}.");

        var frame = p.FrameIndex;
        if (!Vm.EditLayerMotion(layer, "Key layer (agent)", l =>
            {
                // The pivot starts on the drawing for an agent as for the docker.
                Vm.SeedPivot(l, channel, frame);
                LayerMotionOps.SetKey(l, channel, frame, p.Value, ease);
            }))
            return IpcProtocol.Response.Fail(Refusal(layer));

        return IpcProtocol.Response.Success(new
        {
            LayerId = layer.Id,
            FrameIndex = frame,
            Channel = NameOf(channel),
            // Opacity is clamped to 0–1, so say what was stored.
            Value = LayerMotionOps.Get(Vm.Doc.Scene.Layers.First(l => l.Id == layer.Id).Motion!, channel)!
                .Keys!.First(k => k.Frame == frame).Value,
            Ease = NameOf(ease),
        });
    }

    private IpcProtocol.Response ClearLayerKey(IpcProtocol.Request request)
    {
        var p = Payload<LayerKeyRef>(request);
        var layer = ResolveLayer(p.LayerId);
        LayerChannel[] channels;
        if (p.Channel is null) channels = Enum.GetValues<LayerChannel>();
        else if (ChannelOf(p.Channel) is { } one) channels = [one];
        else return IpcProtocol.Response.Fail($"Unknown channel \"{p.Channel}\" — use {ChannelNames}, or omit it for all.");

        var frame = p.FrameIndex;
        var present = channels.Where(c => LayerMotionOps.HasKey(layer, c, frame)).ToList();
        if (present.Count == 0)
            return IpcProtocol.Response.Fail(
                p.Channel is null
                    ? $"Layer \"{layer.Name}\" has no opacity or transform key on frame {frame}."
                    : $"Layer \"{layer.Name}\" has no {NameOf(channels[0])} key on frame {frame}.");

        if (!Vm.EditLayerMotion(layer, "Clear layer keys (agent)", l =>
            {
                foreach (var c in present) LayerMotionOps.ClearKey(l, c, frame);
            }))
            return IpcProtocol.Response.Fail(Refusal(layer));

        return IpcProtocol.Response.Success(new
        {
            LayerId = layer.Id,
            FrameIndex = frame,
            Cleared = present.Select(NameOf).ToList(),
        });
    }

    private IpcProtocol.Response SetLayerPivot(IpcProtocol.Request request)
    {
        var p = Payload<LayerPivotRef>(request);
        var layer = ResolveLayer(p.LayerId);
        if (!double.IsFinite(p.X) || !double.IsFinite(p.Y)
            || Math.Abs(p.X) > LayerMotionOps.MaxPlace || Math.Abs(p.Y) > LayerMotionOps.MaxPlace)
            return IpcProtocol.Response.Fail($"x and y must be finite and within plus or minus {LayerMotionOps.MaxPlace:0} canvas pixels.");
        if (!Vm.EditLayerMotion(layer, "Move pivot (agent)", l =>
            {
                var m = l.Motion ??= new LayerMotion();
                m.PivotX = p.X;
                m.PivotY = p.Y;
            }))
            return IpcProtocol.Response.Fail(Refusal(layer));
        return IpcProtocol.Response.Success(new { LayerId = layer.Id, PivotX = p.X, PivotY = p.Y });
    }

    private IpcProtocol.Response GetLayerMotion(IpcProtocol.Request request)
    {
        var p = request.Payload is null ? new LayerKeyRef() : Payload<LayerKeyRef>(request);
        var layer = ResolveLayer(p.LayerId);
        if (p.FrameIndex < 0) return IpcProtocol.Response.Fail("frameIndex must be 0 or greater.");
        var at = LayerMotionOps.At(layer, p.FrameIndex);
        var channels = new Dictionary<string, object>();
        if (layer.Motion is { } m)
        {
            foreach (var channel in Enum.GetValues<LayerChannel>())
            {
                if (LayerMotionOps.Get(m, channel) is not { IsAnimated: true } param) continue;
                channels[NameOf(channel)] = new
                {
                    Keys = param.Keys!.OrderBy(k => k.Frame)
                        .Select(k => new { k.Frame, k.Value, Ease = NameOf(k.Ease) }).ToList(),
                };
            }
        }
        return IpcProtocol.Response.Success(new
        {
            LayerId = layer.Id,
            Keyed = layer.Motion is { IsKeyed: true },
            // Null until placed; the first rotation or scale key places it
            // on the drawing's centre.
            PivotX = layer.Motion?.PivotX,
            PivotY = layer.Motion?.PivotY,
            Channels = channels,
            At = new
            {
                Frame = p.FrameIndex,
                at.Opacity,
                at.X,
                at.Y,
                Rotation = at.RotationDeg,
                at.ScaleX,
                at.ScaleY,
            },
        });
    }
}
