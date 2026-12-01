using Lightbox.Core.Documents;
using Lightbox.Core.Effects;
using Lightbox.Core.Inbetween;
using Lightbox.Core.Serialization;

namespace Lightbox.Core.Tests;

/// <summary>
/// Keys on a layer's opacity and transform (Q305): one keyed value per channel,
/// on the shared <see cref="EffectParam"/>, absent from the file until used.
/// </summary>
public class LayerMotionTests
{
    static Layer Layer(double opacity = 1) => new() { Name = "L", Opacity = opacity };

    // ---- absent unless used -----------------------------------------------------

    [Fact]
    public void ALayerNobodyKeyedWritesNoMotion()
    {
        var doc = DocumentFactory.CreateDoc(200, 100, 12);

        var json = DocJson.Serialize(doc);

        Assert.DoesNotContain("\"motion\"", json);
    }

    [Fact]
    public void ClearingTheLastKeyLeavesTheLayerAsIfItWasNeverKeyed()
    {
        var doc = DocumentFactory.CreateDoc(200, 100, 12);
        var before = DocJson.Serialize(doc);
        var layer = doc.Scene.Layers[^1];

        LayerMotionOps.SetKey(layer, LayerChannel.X, 4, 30);
        Assert.NotNull(layer.Motion);
        Assert.True(LayerMotionOps.ClearKey(layer, LayerChannel.X, 4));

        Assert.Null(layer.Motion);
        Assert.Equal(before, DocJson.Serialize(doc));
    }

    // ---- opacity ----------------------------------------------------------------

    [Fact]
    public void WithoutOpacityKeysTheLayersOwnOpacityIsRead()
    {
        var layer = Layer(0.6);
        LayerMotionOps.SetKey(layer, LayerChannel.X, 0, 10);

        Assert.Equal(0.6, LayerMotionOps.OpacityAt(layer, 0));
        Assert.Equal(0.6, LayerMotionOps.OpacityAt(layer, 50));
    }

    [Fact]
    public void OpacityKeysReplaceTheLayersOpacityAndEaseBetween()
    {
        var layer = Layer(0.8);
        LayerMotionOps.SetKey(layer, LayerChannel.Opacity, 0, 1.0, Easing.Linear);
        LayerMotionOps.SetKey(layer, LayerChannel.Opacity, 10, 0.0, Easing.Linear);

        Assert.Equal(1.0, LayerMotionOps.OpacityAt(layer, 0), 6);
        Assert.Equal(0.5, LayerMotionOps.OpacityAt(layer, 5), 6);
        Assert.Equal(0.0, LayerMotionOps.OpacityAt(layer, 10), 6);
        // Holds outside the keyed range, as camera and effect keys do.
        Assert.Equal(0.0, LayerMotionOps.OpacityAt(layer, 99), 6);
    }

    [Fact]
    public void ClearingTheLastOpacityKeyKeepsTheValueItHadThere()
    {
        var layer = Layer(0.8);
        LayerMotionOps.SetKey(layer, LayerChannel.Opacity, 3, 0.25);

        LayerMotionOps.ClearKey(layer, LayerChannel.Opacity, 3);

        Assert.Null(layer.Motion);
        Assert.Equal(0.25, layer.Opacity, 6);
    }

    [Fact]
    public void OpacityIsClampedToTheRangeAPixelCanTake()
    {
        var layer = Layer();
        LayerMotionOps.SetKey(layer, LayerChannel.Opacity, 0, 1.7);
        Assert.Equal(1.0, LayerMotionOps.OpacityAt(layer, 0));

        LayerMotionOps.SetKey(layer, LayerChannel.Opacity, 0, -0.3);
        Assert.Equal(0.0, LayerMotionOps.OpacityAt(layer, 0));
    }

    // ---- channels are independent -----------------------------------------------

    [Fact]
    public void KeyingOneChannelPinsNoOther()
    {
        var layer = Layer();
        LayerMotionOps.SetKey(layer, LayerChannel.X, 0, 0, Easing.Linear);
        LayerMotionOps.SetKey(layer, LayerChannel.X, 10, 100, Easing.Linear);
        LayerMotionOps.SetKey(layer, LayerChannel.Rotation, 7, 45);

        var at5 = LayerMotionOps.At(layer, 5);

        Assert.Equal(50, at5.X, 6);
        Assert.Equal(0, at5.Y);
        Assert.Equal(45, at5.RotationDeg, 6);
        Assert.Equal(1, at5.ScaleX);
        Assert.Equal(1, at5.ScaleY);
        Assert.Equal(new[] { 0, 7, 10 }, LayerMotionOps.KeyedFrames(layer));
    }

    [Fact]
    public void SettingAKeyOnAKeyedFrameReplacesIt()
    {
        var layer = Layer();
        LayerMotionOps.SetKey(layer, LayerChannel.Y, 2, 10);
        LayerMotionOps.SetKey(layer, LayerChannel.Y, 2, 20, Easing.Hold);

        var key = Assert.Single(layer.Motion!.Y!.Keys!);
        Assert.Equal(20, key.Value);
        Assert.Equal(Easing.Hold, key.Ease);
    }

    // ---- the transform ------------------------------------------------------------

    [Fact]
    public void AnUnkeyedLayerIsAtRestOnEveryFrame()
    {
        var layer = Layer();

        var placement = LayerMotionOps.At(layer, 12);

        Assert.False(placement.MovesPixels);
        Assert.Equal((3.0, 4.0), placement.Map(3, 4));
    }

    [Fact]
    public void TheTransformTurnsAboutThePivotThenMoves()
    {
        var layer = Layer();
        layer.Motion = new LayerMotion { PivotX = 100, PivotY = 100 };
        LayerMotionOps.SetKey(layer, LayerChannel.Rotation, 0, 90);
        LayerMotionOps.SetKey(layer, LayerChannel.X, 0, 5);

        var p = LayerMotionOps.At(layer, 0);
        var (x, y) = p.Map(110, 100);

        Assert.True(p.MovesPixels);
        Assert.Equal(105, x, 6);   // (10, 0) from the pivot turns to (0, 10), then +5 in x
        Assert.Equal(110, y, 6);
    }

    [Fact]
    public void TheInverseFindsWhereThePenLandsOnTheLayer()
    {
        var layer = Layer();
        layer.Motion = new LayerMotion { PivotX = 40, PivotY = 60 };
        LayerMotionOps.SetKey(layer, LayerChannel.X, 0, -13);
        LayerMotionOps.SetKey(layer, LayerChannel.Y, 0, 22);
        LayerMotionOps.SetKey(layer, LayerChannel.Rotation, 0, 33);
        LayerMotionOps.SetKey(layer, LayerChannel.ScaleX, 0, 1.5);
        LayerMotionOps.SetKey(layer, LayerChannel.ScaleY, 0, 0.75);

        var p = LayerMotionOps.At(layer, 0);
        var (sx, sy) = p.Map(17, 91);

        Assert.True(p.TryInverse(sx, sy, out var lx, out var ly));
        Assert.Equal(17, lx, 6);
        Assert.Equal(91, ly, 6);
    }

    [Fact]
    public void AFlatScaleHasNoInverseAndSaysSo()
    {
        var layer = Layer();
        LayerMotionOps.SetKey(layer, LayerChannel.ScaleX, 0, 0);

        var p = LayerMotionOps.At(layer, 0);

        Assert.False(p.TryInverse(10, 10, out _, out _));
    }

    [Fact]
    public void TheMatrixAgreesWithMap()
    {
        var layer = Layer();
        layer.Motion = new LayerMotion { PivotX = 3, PivotY = -8 };
        LayerMotionOps.SetKey(layer, LayerChannel.Rotation, 0, -71);
        LayerMotionOps.SetKey(layer, LayerChannel.ScaleY, 0, 2);
        LayerMotionOps.SetKey(layer, LayerChannel.Y, 0, 9);

        var p = LayerMotionOps.At(layer, 0);
        var m = p.Matrix; // x' = m[0]x + m[1]y + m[2]; y' = m[3]x + m[4]y + m[5]
        var (x, y) = p.Map(-5, 12);

        Assert.Equal(x, m[0] * -5 + m[1] * 12 + m[2], 6);
        Assert.Equal(y, m[3] * -5 + m[4] * 12 + m[5], 6);
    }

    // ---- the record ---------------------------------------------------------------

    [Fact]
    public void AMotionRoundTripsThroughSaveAndLoad()
    {
        var doc = DocumentFactory.CreateDoc(200, 100, 12);
        var layer = doc.Scene.Layers[^1];
        layer.Motion = new LayerMotion { PivotX = 50, PivotY = 25 };
        LayerMotionOps.SetKey(layer, LayerChannel.Opacity, 0, 1, Easing.Linear);
        LayerMotionOps.SetKey(layer, LayerChannel.Opacity, 8, 0.2);
        LayerMotionOps.SetKey(layer, LayerChannel.ScaleX, 4, 1.25, Easing.Hold);

        var reloaded = DocJson.Deserialize(DocJson.Serialize(doc)).Scene.Layers[^1];

        Assert.Equal(50, reloaded.Motion!.PivotX!.Value);
        Assert.Equal(0.6, LayerMotionOps.OpacityAt(reloaded, 4), 6);
        Assert.Equal(1.25, LayerMotionOps.At(reloaded, 6).ScaleX, 6);
        Assert.Equal(Easing.Hold, reloaded.Motion.ScaleX!.Keys![0].Ease);
        Assert.Null(reloaded.Motion.Rotation);
    }

    [Fact]
    public void CloningALayerCopiesItsMotionRatherThanSharingIt()
    {
        var layer = Layer();
        LayerMotionOps.SetKey(layer, LayerChannel.X, 0, 10);

        var copy = layer.Clone();
        LayerMotionOps.SetKey(copy, LayerChannel.X, 0, 99);

        Assert.Equal(10, LayerMotionOps.At(layer, 0).X);
    }

    [Fact]
    public void OutOfOrderKeysFromAHandEditedFileStillEvaluate()
    {
        var layer = Layer();
        layer.Motion = new LayerMotion
        {
            X = new EffectParam
            {
                Keys =
                [
                    new EffectKey { Frame = 10, Value = 100, Ease = Easing.Linear },
                    new EffectKey { Frame = 0, Value = 0, Ease = Easing.Linear },
                ],
            },
        };

        Assert.Equal(50, LayerMotionOps.At(layer, 5).X, 6);
    }

    // ---- hostile values (sensitivity S2, on review) -----------------------------

    [Fact]
    public void TwoFiniteKeysThatTweenToInfinityReadAsRestAndTheDocumentStillSaves()
    {
        var doc = DocumentFactory.CreateDoc(200, 100, 12);
        var layer = doc.Scene.Layers[^1];
        layer.Motion = new LayerMotion
        {
            X = new EffectParam { Keys = [new() { Frame = 0, Value = 1e308, Ease = Easing.Linear }, new() { Frame = 10, Value = -1e308, Ease = Easing.Linear }] },
            Y = new EffectParam { Keys = [new() { Frame = 0, Value = 1e308, Ease = Easing.Hold }, new() { Frame = 10, Value = -1e308 }] },
        };

        var at = LayerMotionOps.At(layer, 5);
        Assert.True(double.IsFinite(at.X) && double.IsFinite(at.Y));

        // What Key here does with what it reads: store it. It must still save.
        LayerMotionOps.SetKey(layer, LayerChannel.X, 5, at.X);
        LayerMotionOps.SetKey(layer, LayerChannel.Y, 5, double.NaN);
        var json = DocJson.Serialize(doc);
        Assert.Contains("\"motion\"", json);
    }

    [Fact]
    public void ACraftedFileWithOutOfRangeMotionOpensDrawsBoundedAndSaves()
    {
        // 1e400 parses as Infinity under the default options: a file can
        // carry what no key could make.
        var doc = DocumentFactory.CreateDoc(200, 100, 12);
        var json = DocJson.Serialize(doc);
        var layerId = doc.Scene.Layers[^1].Id;
        var anchor = $"\"id\": \"{layerId}\",";
        Assert.Contains(anchor, json);
        var crafted = json.Replace(anchor, anchor
            + " \"motion\": { \"pivotX\": 1e400, "
            + "\"scaleX\": { \"value\": 1, \"keys\": [ { \"frame\": 0, \"value\": 1e-30 } ] }, "
            + "\"rotation\": { \"value\": 0, \"keys\": [ { \"frame\": 0, \"value\": 1e400 } ] } },");

        var loaded = DocJson.Deserialize(crafted);
        var at = LayerMotionOps.At(loaded.Scene.Layers[^1], 0);

        Assert.True(double.IsFinite(at.PivotX) && double.IsFinite(at.RotationDeg));
        Assert.Equal(LayerMotionOps.MinScale, at.ScaleX);
        Assert.All(at.Matrix, v => Assert.True(double.IsFinite(v)));
    }

    [Theory]
    [InlineData("\"pivotX\": 1e400")]
    [InlineData("\"x\": { \"value\": 1e400 }")]
    [InlineData("\"x\": { \"value\": 0, \"keys\": [ { \"frame\": 3, \"value\": 1e400 } ] }")]
    [InlineData("\"opacity\": { \"value\": -1e400, \"keys\": [ { \"frame\": 0, \"value\": 1e400 } ] }")]
    public void AFileCarryingInfinityInItsMotionOpensAndSavesAgain(string field)
    {
        // The adversary's find: bounding at render does not reach the raw
        // fields a save writes.
        var doc = DocumentFactory.CreateDoc(200, 100, 12);
        var json = DocJson.Serialize(doc);
        var layerId = doc.Scene.Layers[^1].Id;
        var anchor = $"\"id\": \"{layerId}\",";
        var crafted = json.Replace(anchor, anchor + " \"motion\": { " + field + " },");

        var loaded = DocJson.Deserialize(crafted);

        var resaved = DocJson.Serialize(loaded);
        Assert.Contains("\"motion\"", resaved);
    }
}
