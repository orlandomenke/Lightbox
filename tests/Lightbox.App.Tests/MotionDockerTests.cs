using Avalonia.Headless.XUnit;
using Lightbox.App.Docking;
using Lightbox.App.Services;
using Lightbox.App.ViewModels;
using Lightbox.App.Views;
using Lightbox.Core.Documents;
using Lightbox.Core.Inbetween;
using Lightbox.Core.Serialization;

namespace Lightbox.App.Tests;

/// <summary>
/// The Motion docker (Q305 answers 7 and 8): the active layer's opacity and
/// transform at the playhead, each a field that keys its channel there —
/// absent until asked for, undoable, and in the shortcut registry.
/// </summary>
public class MotionDockerTests : BrushStateIsolated
{
    static MainViewModel Vm(int frames = 12)
    {
        var vm = VmLayers.BareVm();
        vm.Doc.Scene.FrameCount = frames;
        return vm;
    }

    static MotionChannelRow Row(MainViewModel vm, LayerChannel channel) =>
        vm.LayerMotionPanel.Channels.Single(r => r.Channel == channel);

    // ---- registration ------------------------------------------------------------

    [Fact]
    public void TheDockerIsRegisteredAndAbsentUntilAskedFor()
    {
        Assert.Contains(DockPanels.All, p => p.Id == DockPanelId.Motion);
        Assert.Equal("Motion", DockPanels.TitleOf(DockPanelId.Motion));
        Assert.False(DockLayout.Default().IsVisible(DockPanelId.Motion));
        var ids = new ShortcutMap().Definitions.Select(d => d.Id).ToList();
        Assert.Contains("docker.motion", ids);
        Assert.Contains("motion.keyHere", ids);
        Assert.Contains("motion.clearHere", ids);
    }

    [AvaloniaFact]
    public void TheWindowMenuShowsAndHidesIt()
    {
        var vm = new MainViewModel();
        Assert.False(vm.Workspace.MotionDockerVisible);
        vm.ToggleMotionDockerCommand.Execute(null);
        Assert.True(vm.Workspace.MotionDockerVisible);
        vm.ToggleMotionDockerCommand.Execute(null);
        Assert.False(vm.Workspace.MotionDockerVisible);
    }

    [AvaloniaFact]
    public void ThePanelBuildsOnItsViewModel()
    {
        var vm = Vm();
        var panel = new MotionPanel { DataContext = vm.LayerMotionPanel };
        Assert.NotNull(panel);
        Assert.Equal(6, vm.LayerMotionPanel.Channels.Count);
    }

    // ---- fields key their channel ------------------------------------------------

    [AvaloniaFact]
    public void TypingAValueKeysThatChannelAtThePlayheadAsOneUndoStep()
    {
        var vm = Vm();
        vm.CurrentFrameIndex = 3;

        Row(vm, LayerChannel.X).Value = 40;

        var layer = vm.PaintLayer();
        Assert.True(LayerMotionOps.HasKey(layer, LayerChannel.X, 3));
        Assert.False(LayerMotionOps.HasKey(layer, LayerChannel.Y, 3)); // nothing else pinned
        Assert.Equal(40, LayerMotionOps.At(layer, 3).X);

        vm.UndoCommand.Execute(null);
        Assert.Null(vm.PaintLayer().Motion);
    }

    [AvaloniaFact]
    public void AFieldReadsTheEasedValueAtThePlayhead()
    {
        var vm = Vm();
        var layer = vm.PaintLayer();
        LayerMotionOps.SetKey(layer, LayerChannel.Y, 0, 0, Easing.Linear);
        LayerMotionOps.SetKey(layer, LayerChannel.Y, 10, 100, Easing.Linear);

        vm.CurrentFrameIndex = 5;

        Assert.Equal(50, Row(vm, LayerChannel.Y).Value, 6);
        Assert.False(Row(vm, LayerChannel.Y).IsKeyedHere);
        Assert.True(Row(vm, LayerChannel.Y).IsAnimated);
    }

    [AvaloniaFact]
    public void TheKeyToggleKeysTheValueShownAndClearsIt()
    {
        var vm = Vm();
        vm.PaintLayer().Opacity = 0.7;
        vm.CurrentFrameIndex = 2;
        var opacity = Row(vm, LayerChannel.Opacity);
        Assert.Equal(70, opacity.Value, 6); // opacity is shown as a percentage

        opacity.IsKeyedHere = true;
        Assert.True(LayerMotionOps.HasKey(vm.PaintLayer(), LayerChannel.Opacity, 2));
        Assert.Equal(0.7, LayerMotionOps.OpacityAt(vm.PaintLayer(), 2), 6);

        opacity.IsKeyedHere = false;
        Assert.Null(vm.PaintLayer().Motion);
        Assert.Equal(0.7, vm.PaintLayer().Opacity, 6);
    }

    [AvaloniaFact]
    public void TheEaseOfTheKeyHereCanBeChanged()
    {
        var vm = Vm();
        vm.CurrentFrameIndex = 1;
        Row(vm, LayerChannel.Rotation).Value = 15;

        Row(vm, LayerChannel.Rotation).Ease = Easing.Hold;

        Assert.Equal(Easing.Hold, LayerMotionOps.EaseAt(vm.PaintLayer(), LayerChannel.Rotation, 1));
    }

    [AvaloniaFact]
    public void ThePivotIsAPlaceNotAKey()
    {
        var vm = Vm();

        vm.LayerMotionPanel.PivotX = 120;
        vm.LayerMotionPanel.PivotY = 80;

        var motion = vm.PaintLayer().Motion!;
        Assert.Equal(120, motion.PivotX);
        Assert.Equal(80, motion.PivotY);
        Assert.Empty(LayerMotionOps.KeyedFrames(vm.PaintLayer()));
    }

    // ---- the two commands ----------------------------------------------------------

    [AvaloniaFact]
    public void KeyHereKeysEveryChannelAtWhatItShowsAndClearHereTakesThemOff()
    {
        var vm = Vm();
        vm.CurrentFrameIndex = 4;

        vm.KeyLayerMotionHereCommand.Execute(null);
        var layer = vm.PaintLayer();
        foreach (var channel in Enum.GetValues<LayerChannel>())
            Assert.True(LayerMotionOps.HasKey(layer, channel, 4), channel.ToString());
        Assert.False(LayerMotionOps.MovesPixels(layer, 4)); // keyed at rest, nothing moved

        vm.ClearLayerMotionHereCommand.Execute(null);
        Assert.Null(vm.PaintLayer().Motion);
    }

    [AvaloniaFact]
    public void TheLayersOpacitySliderKeysOpacityOnceOpacityIsKeyed()
    {
        var vm = Vm();
        var layer = vm.PaintLayer();
        LayerMotionOps.SetKey(layer, LayerChannel.Opacity, 0, 1);
        vm.CurrentFrameIndex = 6;

        vm.ActiveLayerOpacity = 30;

        Assert.True(LayerMotionOps.HasKey(layer, LayerChannel.Opacity, 6));
        Assert.Equal(0.3, LayerMotionOps.OpacityAt(layer, 6), 6);
        Assert.Equal(1.0, LayerMotionOps.OpacityAt(layer, 0), 6);
        Assert.Equal(30, vm.ActiveLayerOpacity);
    }

    [AvaloniaFact]
    public void AnUnkeyedLayersSliderStillJustSetsItsOpacity()
    {
        var vm = Vm();

        vm.ActiveLayerOpacity = 40;

        Assert.Null(vm.PaintLayer().Motion);
        Assert.Equal(0.4, vm.PaintLayer().Opacity, 6);
        Assert.DoesNotContain("\"motion\"", DocJson.Serialize(vm.Doc));
    }

    [AvaloniaFact]
    public void TheRulerShowsTheActiveLayersKeys()
    {
        var vm = Vm();
        LayerMotionOps.SetKey(vm.PaintLayer(), LayerChannel.X, 2, 10);
        LayerMotionOps.SetKey(vm.PaintLayer(), LayerChannel.Opacity, 7, 0.5);
        vm.NotifyLayerMotion();

        Assert.Equal(new[] { 2, 7 }, vm.LayerMotionKeyedFrames);
    }
}
