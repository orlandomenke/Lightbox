using Lightbox.App.Rendering;
using Lightbox.App.Services;
using Lightbox.Core.Documents;
using Lightbox.Core.Inbetween;
using Lightbox.Raster;
using SkiaSharp;
using Xunit;

namespace Lightbox.App.Tests;

/// <summary>
/// A layer's keyed opacity and transform (Q305) reach the canvas composite:
/// the layer is drawn where and as strongly as its keys say on that frame, and
/// a layer nobody keyed is drawn exactly as before.
/// </summary>
public class LayerMotionRenderTests
{
    const int W = 240, H = 80;

    /// <summary>One layer, two cels, an opaque red square at x 20–40, y 30–50 on each.</summary>
    static (Scene Scene, Layer Layer) RedSquare()
    {
        var layer = new Layer { Name = "art" };
        for (var i = 0; i < 2; i++)
        {
            var frame = new Frame();
            frame.Strokes.Add(new Stroke
            {
                Tool = ToolKind.Fill,
                Color = "#ff0000",
                Points =
                [
                    new StrokePoint(20, 30, 1), new StrokePoint(40, 30, 1),
                    new StrokePoint(40, 50, 1), new StrokePoint(20, 50, 1),
                ],
                Brush = new BrushSettings { Opacity = 1, AntiAlias = false },
            });
            layer.Cels.Add(new Cel { Frame = frame });
        }
        var scene = new Scene { Width = W, Height = H, FrameCount = 2 };
        scene.Layers.Add(layer);
        return (scene, layer);
    }

    static SKBitmap Compose(Scene scene, int frame, bool playing = false, OnionSettings? onion = null)
    {
        var state = new ScenePassBuilder.State(
            frame, null, playing, false, HaveViewport: playing,
            onion ?? new OnionSettings { Enabled = false }, false);
        var result = ScenePassBuilder.Build(
            scene, state, new FrameBitmapCache(), new TileFallbackTally(), ScenePassBuilder.LiveEdit.None);
        using var image = SceneRenderer.Compose(W, H, result.Passes, SKColors.Transparent);
        var shot = new SKBitmap(new SKImageInfo(W, H, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        Assert.True(image.ReadPixels(shot.Info, shot.GetPixels(), shot.RowBytes, 0, 0));
        return shot;
    }

    static byte AlphaAt(SKBitmap shot, int x, int y) => shot.GetPixel(x, y).Alpha;

    [Fact]
    public void AKeyedMoveDrawsTheLayerWhereItsKeysSay()
    {
        var (scene, layer) = RedSquare();
        LayerMotionOps.SetKey(layer, LayerChannel.X, 0, 100);

        using var shot = Compose(scene, 0);

        Assert.Equal(0, AlphaAt(shot, 30, 40));     // not where it was drawn
        Assert.Equal(255, AlphaAt(shot, 130, 40));  // where the key puts it
    }

    [Fact]
    public void AKeyedTurnIsAboutThePivot()
    {
        var (scene, layer) = RedSquare();
        layer.Motion = new LayerMotion { PivotX = 50, PivotY = 40 };
        // Half a turn about a point 20 px right of the square's centre puts the
        // square 40 px further right: x 20–40 lands on 60–80.
        LayerMotionOps.SetKey(layer, LayerChannel.Rotation, 0, 180);

        using var shot = Compose(scene, 0);

        Assert.Equal(0, AlphaAt(shot, 30, 40));
        Assert.Equal(255, AlphaAt(shot, 70, 40));
    }

    [Fact]
    public void AKeyedFadeDrawsTheLayerAtItsKeyedOpacity()
    {
        var (scene, layer) = RedSquare();
        layer.Opacity = 1;
        LayerMotionOps.SetKey(layer, LayerChannel.Opacity, 0, 1, Easing.Linear);
        LayerMotionOps.SetKey(layer, LayerChannel.Opacity, 1, 0.2, Easing.Linear);

        using var at0 = Compose(scene, 0);
        using var at1 = Compose(scene, 1);

        // An opaque fill drawn once — nothing accumulates, so the alpha read is
        // the opacity and not a saturated stack of dabs.
        Assert.Equal(255, AlphaAt(at0, 30, 40));
        Assert.InRange(AlphaAt(at1, 30, 40), 49, 53);
    }

    [Fact]
    public void ALayerWithAMotionButNoKeysDrawsExactlyAsOneWithout()
    {
        var (plain, _) = RedSquare();
        var (pivoted, layer) = RedSquare();
        layer.Motion = new LayerMotion { PivotX = 77, PivotY = 5 };

        using var a = Compose(plain, 0);
        using var b = Compose(pivoted, 0);

        Assert.Equal(a.Bytes, b.Bytes);
    }

    [Fact]
    public void AMovedLayerIsNotHandedToTheTiles()
    {
        // The tiled compositor places a frame where it was drawn; a moved layer
        // has to take the bounded route or it would show at rest while playing.
        var (scene, layer) = RedSquare();
        LayerMotionOps.SetKey(layer, LayerChannel.X, 0, 100);

        var state = new ScenePassBuilder.State(
            0, null, IsPlaying: true, false, HaveViewport: true, new OnionSettings { Enabled = false }, false);
        var plan = ScenePassBuilder.Describe(
            scene, state, new FrameBitmapCache(), new TileFallbackTally(), ScenePassBuilder.LiveEdit.None);

        Assert.DoesNotContain(plan.Specs, s => s.SourceFrame is not null);
    }

    [Fact]
    public void AGhostIsDrawnWhereItsOwnFrameHadTheLayer()
    {
        var (scene, layer) = RedSquare();
        LayerMotionOps.SetKey(layer, LayerChannel.X, 0, 0, Easing.Linear);
        LayerMotionOps.SetKey(layer, LayerChannel.X, 1, 100, Easing.Linear);
        layer.OnionEnabled = true;
        var onion = new OnionSettings { Enabled = true, Before = 1, After = 0 };

        var state = new ScenePassBuilder.State(1, null, false, false, false, onion, false);
        var specs = ScenePassBuilder.Describe(
            scene, state, new FrameBitmapCache(), new TileFallbackTally(), ScenePassBuilder.LiveEdit.None).Specs;

        // The drawing at frame 1 is moved by 100; its ghost from frame 0 is not.
        var own = Assert.Single(specs, s => s.Tint is null);
        Assert.Equal(100, own.Matrix!.Value.TransX, 3);
        var ghost = Assert.Single(specs, s => s.Tint is not null);
        Assert.True(ghost.Matrix is null || Math.Abs(ghost.Matrix.Value.TransX) < 1e-6);
    }

    // ---- shapes ------------------------------------------------------------------

    static Layer BlueBar(string name = "shade")
    {
        var layer = new Layer { Name = name };
        for (var i = 0; i < 2; i++)
        {
            var frame = new Frame();
            frame.Strokes.Add(new Stroke
            {
                Tool = ToolKind.Fill,
                Color = "#0000ff",
                Points =
                [
                    new StrokePoint(0, 30, 1), new StrokePoint(W, 30, 1),
                    new StrokePoint(W, 50, 1), new StrokePoint(0, 50, 1),
                ],
                Brush = new BrushSettings { Opacity = 1, AntiAlias = false },
            });
            layer.Cels.Add(new Cel { Frame = frame });
        }
        return layer;
    }

    [Fact]
    public void ALayerClippedToAMovedBaseIsCarvedWhereTheBaseIsDrawn()
    {
        var (scene, baseLayer) = RedSquare();
        var shade = BlueBar();
        shade.ClipToBelow = true;
        scene.Layers.Add(shade);
        LayerMotionOps.SetKey(baseLayer, LayerChannel.X, 0, 100);

        using var shot = Compose(scene, 0);

        var there = shot.GetPixel(130, 40);
        Assert.Equal(255, there.Blue);       // the shade shows over the moved base
        Assert.Equal(0, AlphaAt(shot, 30, 40)); // and not where the base was drawn
        Assert.Equal(0, AlphaAt(shot, 80, 40)); // nor anywhere else on the bar
    }

    [Fact]
    public void AMovedLayerClippedToABaseAtRestIsCarvedByTheBaseWhereItIs()
    {
        // The other way round: the shade moves and the base does not, so the
        // carve must stay put while the shade's own pixels move.
        var (scene, _) = RedSquare();
        var shade = BlueBar();
        shade.ClipToBelow = true;
        scene.Layers.Add(shade);
        LayerMotionOps.SetKey(shade, LayerChannel.X, 0, 10);

        using var shot = Compose(scene, 0);

        // The bar is wide enough to cover the base either way, so only the
        // carve decides: the base's 20–40, not 30–50 as the shade's own move
        // would put it.
        Assert.Equal(255, shot.GetPixel(25, 40).Blue);
        Assert.NotEqual(255, shot.GetPixel(45, 40).Blue);
    }

    [Fact]
    public void AMovedLayersOwnMaskMovesWithIt()
    {
        var (scene, layer) = RedSquare();
        // A mask covering only the left half of the square, as drawn.
        var maskFrame = new Frame();
        maskFrame.Strokes.Add(new Stroke
        {
            Tool = ToolKind.Fill,
            Color = "#ffffff",
            Points =
            [
                new StrokePoint(20, 30, 1), new StrokePoint(30, 30, 1),
                new StrokePoint(30, 50, 1), new StrokePoint(20, 50, 1),
            ],
            Brush = new BrushSettings { Opacity = 1, AntiAlias = false },
        });
        layer.Mask = new LayerMask { Frame = maskFrame };
        LayerMotionOps.SetKey(layer, LayerChannel.X, 0, 100);

        using var shot = Compose(scene, 0);

        Assert.Equal(255, AlphaAt(shot, 125, 40)); // the masked-in half, moved
        Assert.Equal(0, AlphaAt(shot, 135, 40));   // the masked-out half stays out
    }

    // ---- the exports ------------------------------------------------------------

    static Doc AsDoc(Scene scene) => new() { Scene = scene };

    [Fact]
    public void AnExportedFrameShowsTheLayerWhereTheCanvasDoes()
    {
        var (scene, layer) = RedSquare();
        scene.TransparentBackground = true;
        LayerMotionOps.SetKey(layer, LayerChannel.X, 0, 100);
        LayerMotionOps.SetKey(layer, LayerChannel.Opacity, 0, 0.5);

        using var image = SequenceExporter.RenderFrame(AsDoc(scene), new FrameBitmapCache(), 0, withoutPaper: true);
        using var shot = new SKBitmap(new SKImageInfo(W, H, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        Assert.True(image.ReadPixels(shot.Info, shot.GetPixels(), shot.RowBytes, 0, 0));

        Assert.Equal(0, AlphaAt(shot, 30, 40));
        Assert.InRange(AlphaAt(shot, 130, 40), 125, 130);
    }

    [Fact]
    public void AnSvgCarriesTheKeyedPlacementAsTheGroupsTransform()
    {
        var (scene, layer) = RedSquare();
        LayerMotionOps.SetKey(layer, LayerChannel.X, 1, 100);
        LayerMotionOps.SetKey(layer, LayerChannel.Opacity, 1, 0.5);

        var svg = SvgExporter.Build(AsDoc(scene), frameIndex: 1).Xml;

        Assert.Contains("transform=\"matrix(1 0 0 1 100 0)\"", svg);
        Assert.Contains("opacity=\"0.5\"", svg);
    }

    [Fact]
    public void AnSvgOfAnUnkeyedLayerHasNoTransform()
    {
        var (scene, _) = RedSquare();

        var svg = SvgExporter.Build(AsDoc(scene)).Xml;

        Assert.DoesNotContain("transform=", svg);
    }
}
