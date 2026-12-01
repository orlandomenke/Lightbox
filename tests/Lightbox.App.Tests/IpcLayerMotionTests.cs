using System.Text.Json;
using Avalonia.Headless.XUnit;
using Lightbox.App.Services;
using Lightbox.App.ViewModels;
using Lightbox.Core.Documents;
using Lightbox.Core.Inbetween;

namespace Lightbox.App.Tests;

/// <summary>
/// A layer's opacity and transform keys over MCP (Q305): an agent can fade,
/// slide, turn and scale a layer, read back what is keyed, and every refusal
/// says why — an agent cannot see the timeline, so a quiet no-op is the
/// failure to avoid.
/// </summary>
public class IpcLayerMotionTests
{
    static (MainViewModel Vm, IpcDocumentApi Api) Api()
    {
        var vm = new MainViewModel(null);
        vm.Doc.Scene.FrameCount = 12;
        return (vm, new IpcDocumentApi(vm));
    }

    static IpcProtocol.Request Req(string op, object? payload = null) => new()
    {
        Op = op,
        Payload = payload is null ? null : JsonSerializer.SerializeToElement(payload, IpcProtocol.Json),
    };

    [AvaloniaFact]
    public void SetLayerKeyKeysOneChannelAsOneUndoStep()
    {
        var (vm, api) = Api();

        var resp = api.Handle(Req("set_layer_motion_key", new { frameIndex = 4, channel = "x", value = 30, ease = "linear" }));

        Assert.True(resp.Ok, resp.Error);
        var layer = vm.PaintLayer();
        Assert.True(LayerMotionOps.HasKey(layer, LayerChannel.X, 4));
        Assert.Equal(Easing.Linear, LayerMotionOps.EaseAt(layer, LayerChannel.X, 4));
        Assert.False(LayerMotionOps.HasKey(layer, LayerChannel.Y, 4));

        vm.UndoCommand.Execute(null);
        Assert.Null(vm.PaintLayer().Motion);
    }

    [AvaloniaFact]
    public void AnUnknownChannelOrEaseIsRefusedByName()
    {
        var (vm, api) = Api();

        var channel = api.Handle(Req("set_layer_motion_key", new { frameIndex = 0, channel = "skew", value = 1 }));
        var ease = api.Handle(Req("set_layer_motion_key", new { frameIndex = 0, channel = "y", value = 1, ease = "bounce" }));

        Assert.False(channel.Ok);
        Assert.Contains("skew", channel.Error);
        Assert.False(ease.Ok);
        Assert.Contains("bounce", ease.Error);
        Assert.Null(vm.PaintLayer().Motion);
    }

    [AvaloniaFact]
    public void ANegativeFrameOrAScaleOfZeroIsRefused()
    {
        // A layer scaled flat draws nothing and cannot be painted on — an
        // agent that asks for it has almost certainly mistaken scale for a delta.
        var (vm, api) = Api();

        Assert.False(api.Handle(Req("set_layer_motion_key", new { frameIndex = -1, channel = "x", value = 1 })).Ok);
        var flat = api.Handle(Req("set_layer_motion_key", new { frameIndex = 0, channel = "scaleX", value = 0 }));
        Assert.False(flat.Ok);
        Assert.Contains("scale", flat.Error);
        Assert.Null(vm.PaintLayer().Motion);
    }

    [AvaloniaFact]
    public void ClearLayerKeySaysWhenThereWasNothingToClear()
    {
        var (vm, api) = Api();
        Assert.True(api.Handle(Req("set_layer_motion_key", new { frameIndex = 2, channel = "opacity", value = 0.5 })).Ok);

        var miss = api.Handle(Req("clear_layer_motion_key", new { frameIndex = 3 }));
        var hit = api.Handle(Req("clear_layer_motion_key", new { frameIndex = 2 }));

        Assert.False(miss.Ok);
        Assert.True(hit.Ok, hit.Error);
        Assert.Null(vm.PaintLayer().Motion);
        Assert.Equal(0.5, vm.PaintLayer().Opacity, 6);
    }

    [AvaloniaFact]
    public void GetLayerMotionReadsBackTheKeysAndThePivot()
    {
        var (_, api) = Api();
        api.Handle(Req("set_layer_pivot", new { x = 64, y = 32 }));
        api.Handle(Req("set_layer_motion_key", new { frameIndex = 0, channel = "rotation", value = 0 }));
        api.Handle(Req("set_layer_motion_key", new { frameIndex = 6, channel = "rotation", value = 90, ease = "hold" }));

        var resp = api.Handle(Req("get_layer_motion", new { frameIndex = 3 }));

        Assert.True(resp.Ok, resp.Error);
        var p = resp.Payload!.Value;
        Assert.Equal(64, p.GetProperty("pivotX").GetDouble());
        var rotation = p.GetProperty("channels").GetProperty("rotation");
        Assert.Equal(2, rotation.GetProperty("keys").GetArrayLength());
        Assert.Equal("hold", rotation.GetProperty("keys")[1].GetProperty("ease").GetString());
        Assert.InRange(p.GetProperty("at").GetProperty("rotation").GetDouble(), 1, 89);
    }

    [AvaloniaFact]
    public void ALayerNobodyKeyedReadsAsAtRest()
    {
        var (_, api) = Api();

        var resp = api.Handle(Req("get_layer_motion", new { frameIndex = 0 }));

        Assert.True(resp.Ok, resp.Error);
        Assert.False(resp.Payload!.Value.GetProperty("keyed").GetBoolean());
    }

    [AvaloniaFact]
    public void AnAgentsFirstTurnSeedsThePivotAsTheDockersDoes()
    {
        var (vm, api) = Api();

        Assert.True(api.Handle(Req("set_layer_motion_key", new { frameIndex = 0, channel = "rotation", value = 30 })).Ok);

        Assert.NotNull(vm.PaintLayer().Motion!.PivotX);
    }

    [AvaloniaFact]
    public void AHiddenLayerIsRefusedWithTheReasonNotJustThatItFailed()
    {
        var (vm, api) = Api();
        vm.PaintLayer().Visible = false;

        var resp = api.Handle(Req("set_layer_motion_key", new { frameIndex = 0, channel = "x", value = 5 }));

        Assert.False(resp.Ok);
        Assert.Contains("hidden", resp.Error);
    }

    [AvaloniaFact]
    public void GetSceneMarksAKeyedLayerAndSaysNothingOfAnUnkeyedOne()
    {
        var (_, api) = Api();
        var before = api.Handle(Req("get_scene")).Payload!.Value.GetRawText();
        Assert.DoesNotContain("hasMotion", before);

        api.Handle(Req("set_layer_motion_key", new { frameIndex = 0, channel = "y", value = 3 }));

        Assert.Contains("\"hasMotion\":true", api.Handle(Req("get_scene")).Payload!.Value.GetRawText());
    }

    [AvaloniaFact]
    public void AnOpacityOutsideTheRangeIsClampedAndTheReplySaysWhatWasStored()
    {
        var (_, api) = Api();

        var resp = api.Handle(Req("set_layer_motion_key", new { frameIndex = 0, channel = "opacity", value = 1.7 }));

        Assert.True(resp.Ok, resp.Error);
        Assert.Equal(1, resp.Payload!.Value.GetProperty("value").GetDouble());
        Assert.Equal("linear", resp.Payload!.Value.GetProperty("ease").GetString());
    }

    [AvaloniaFact]
    public void ValuesBeyondTheBoundsAreRefusedSoNoTweenCanOverflow()
    {
        var (vm, api) = Api();

        Assert.False(api.Handle(Req("set_layer_motion_key", new { frameIndex = 0, channel = "x", value = 1e308 })).Ok);
        Assert.False(api.Handle(Req("set_layer_pivot", new { x = 1e300, y = 0 })).Ok);
        Assert.False(api.Handle(Req("set_layer_motion_key", new { frameIndex = 0, channel = "scaleX", value = 1e-6 })).Ok);
        Assert.Null(vm.PaintLayer().Motion);
    }
}
