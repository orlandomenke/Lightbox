using Lightbox.Import;
using SkiaSharp;

namespace Lightbox.Raster.Tests;

/// <summary>
/// Reading a Krita file: the layer stack in Lightbox's order, the timing, each
/// keyframe's drawing where Krita would show it, and refusals by name.
/// </summary>
public class KraReadTests
{
    private static (byte R, byte G, byte B, byte A) At(SKBitmap bitmap, int x, int y)
    {
        var c = bitmap.GetPixel(x, y);
        return (c.Red, c.Green, c.Blue, c.Alpha);
    }

    // ---- LZF ---------------------------------------------------------------------

    [Fact]
    public void LzfUnpacksLiteralsAndOverlappingReferences()
    {
        // "ab" as a literal, then a distance-2 reference of 6 that overlaps
        // what it writes: abababab.
        byte[] packed = [1, (byte)'a', (byte)'b', (6 - 2) << 5, 1];
        var target = new byte[8];

        var written = Lzf.Decompress(packed, target);

        Assert.Equal(8, written);
        Assert.Equal("abababab", System.Text.Encoding.ASCII.GetString(target));
    }

    [Fact]
    public void WhatTheFixturePacksUnpacksToTheSameBytes()
    {
        var plane = new byte[64 * 64 * 4];
        for (var i = 0; i < plane.Length; i++) plane[i] = (byte)(i / 700 % 3 == 0 ? 9 : i % 251);
        var target = new byte[plane.Length];

        Assert.Equal(plane.Length, Lzf.Decompress(KraFixture.Pack(plane), target));
        Assert.Equal(plane, target);
    }

    // ---- the stack and the timing -------------------------------------------------

    [Fact]
    public void TheStackComesBottomFirstWithItsLook()
    {
        var bytes = new KraFixture
        {
            Width = 64,
            Height = 64,
            Layers =
            {
                new KraLayerFixture { Name = "Top", Opacity = 128, CompositeOp = "multiply", Visible = false, Locked = true },
                KraLayerFixture.Solid("Bottom", 10, 20, 30),
            },
        }.Build();

        using var kra = KraReader.Read(bytes);

        Assert.Equal(["Bottom", "Top"], kra.Layers.Select(l => l.Name));
        var top = kra.Layers[1];
        Assert.Equal(128 / 255.0, top.Opacity, 6);
        Assert.Equal("multiply", top.CompositeOp);
        Assert.False(top.Visible);
        Assert.True(top.Locked);
    }

    [Fact]
    public void TheFrameRateAndPlayRangeAreRead()
    {
        var bytes = new KraFixture { Fps = 12, Range = (3, 40), Layers = { KraLayerFixture.Solid("A", 1, 2, 3) } }.Build();

        using var kra = KraReader.Read(bytes);

        Assert.Equal(12, kra.Fps);
        Assert.Equal((3, 40), kra.Range);
    }

    [Fact]
    public void AFileWithNoAnimationIsAStill()
    {
        var bytes = new KraFixture { Range = null, Layers = { KraLayerFixture.Solid("A", 1, 2, 3) } }.Build();

        using var kra = KraReader.Read(bytes);

        Assert.Null(kra.Range);
        var layer = Assert.Single(kra.Layers);
        Assert.False(layer.Animated);
        Assert.Equal(0, Assert.Single(layer.Keyframes).Time);
    }

    [Fact]
    public void GroupsNestWithTheirChildrenBottomFirst()
    {
        var group = new KraLayerFixture { Name = "Char", NodeType = "grouplayer", Collapsed = true };
        group.Children.Add(KraLayerFixture.Solid("Line", 0, 0, 0));
        group.Children.Add(KraLayerFixture.Solid("Colour", 200, 0, 0));
        var bytes = new KraFixture { Layers = { group } }.Build();

        using var kra = KraReader.Read(bytes);

        var folder = Assert.Single(kra.Layers);
        Assert.Equal(KraNodeKind.Group, folder.Kind);
        Assert.True(folder.Collapsed);
        Assert.Equal(["Colour", "Line"], folder.Children.Select(c => c.Name));
    }

    // ---- drawings ------------------------------------------------------------------

    [Fact]
    public void KeyframesComeInTimeOrderAndACloneIsOneDrawing()
    {
        var a = KraDrawingFixture.Solid(255, 0, 0);
        var b = KraDrawingFixture.Solid(0, 255, 0);
        var layer = new KraLayerFixture { Name = "Run" };
        layer.Keyframes.Add(new KraKeyFixture(6, a));
        layer.Keyframes.Add(new KraKeyFixture(0, a));
        layer.Keyframes.Add(new KraKeyFixture(3, b));
        var bytes = new KraFixture { Layers = { layer } }.Build();

        using var kra = KraReader.Read(bytes);

        var keys = Assert.Single(kra.Layers).Keyframes;
        Assert.Equal([0, 3, 6], keys.Select(k => k.Time));
        Assert.Same(keys[0].Drawing, keys[2].Drawing);
        Assert.NotSame(keys[0].Drawing, keys[1].Drawing);
    }

    [Fact]
    public void ATileIsPlanarBgraAndLandsAtItsPlaceOnTheCanvas()
    {
        var drawing = new KraDrawingFixture();
        drawing.Tiles.Add(new KraTileFixture(64, 0, (x, y) => x == 3 && y == 5 ? ((byte)10, (byte)20, (byte)30, (byte)200) : ((byte)0, (byte)0, (byte)0, (byte)0)));
        var layer = new KraLayerFixture { Name = "Dot", Still = drawing };
        var bytes = new KraFixture { Width = 128, Height = 64, Layers = { layer } }.Build();

        using var kra = KraReader.Read(bytes);
        using var pixels = kra.Layers[0].Keyframes[0].Drawing.Decode(out var cropped);

        Assert.False(cropped);
        Assert.Equal(((byte)10, (byte)20, (byte)30, (byte)200), At(pixels, 64 + 3, 5));
        Assert.Equal(0, At(pixels, 3, 5).A);
    }

    [Fact]
    public void AKeyframesOffsetMovesItsDrawingAndTheLayersOwnPositionDoesNot()
    {
        // The layer's x/y say where the current frame sat when Krita saved; for
        // an animated layer the keyframe's offset is what places the drawing.
        var layer = new KraLayerFixture { Name = "Ball", X = 500, Y = 255 };
        layer.Keyframes.Add(new KraKeyFixture(0, KraDrawingFixture.Solid(255, 255, 255), X: 64, Y: 32));
        var bytes = new KraFixture { Width = 256, Height = 128, Layers = { layer } }.Build();

        using var kra = KraReader.Read(bytes);
        using var pixels = kra.Layers[0].Keyframes[0].Drawing.Decode(out _);

        Assert.Equal(255, At(pixels, 64, 32).A);
        Assert.Equal(0, At(pixels, 63, 32).A);
        Assert.Equal(0, At(pixels, 64 + 64, 32).A);
    }

    [Fact]
    public void AStillLayersOwnPositionDoesPlaceIt()
    {
        var layer = KraLayerFixture.Solid("Card", 0, 0, 255);
        layer.X = 10;
        layer.Y = 20;
        var bytes = new KraFixture { Width = 128, Height = 128, Range = null, Layers = { layer } }.Build();

        using var kra = KraReader.Read(bytes);
        using var pixels = kra.Layers[0].Keyframes[0].Drawing.Decode(out _);

        Assert.Equal(255, At(pixels, 10, 20).A);
        Assert.Equal(0, At(pixels, 9, 20).A);
    }

    [Fact]
    public void TheDefaultPixelFillsWhatNoTileCovers()
    {
        // Krita's Background is a default pixel and no tiles at all.
        var layer = new KraLayerFixture { Name = "Background", DefaultPixel = [0xb4, 0xb4, 0xb4, 0xff] };
        var bytes = new KraFixture { Width = 100, Height = 70, Layers = { layer } }.Build();

        using var kra = KraReader.Read(bytes);
        var drawing = kra.Layers[0].Keyframes[0].Drawing;
        using var pixels = drawing.Decode(out _);

        Assert.False(drawing.IsBlank);
        Assert.Equal(((byte)0xb4, (byte)0xb4, (byte)0xb4, (byte)255), At(pixels, 99, 69));
    }

    [Fact]
    public void ABlankKeyframeIsBlank()
    {
        var layer = new KraLayerFixture { Name = "Gap" };
        layer.Keyframes.Add(new KraKeyFixture(0, KraDrawingFixture.Solid(1, 2, 3)));
        layer.Keyframes.Add(new KraKeyFixture(4, KraDrawingFixture.Blank()));
        var bytes = new KraFixture { Layers = { layer } }.Build();

        using var kra = KraReader.Read(bytes);

        Assert.False(kra.Layers[0].Keyframes[0].Drawing.IsBlank);
        Assert.True(kra.Layers[0].Keyframes[1].Drawing.IsBlank);
    }

    [Fact]
    public void PaintOffTheCanvasIsCroppedAndSaidSo()
    {
        var layer = new KraLayerFixture { Name = "Wide" };
        layer.Keyframes.Add(new KraKeyFixture(0, KraDrawingFixture.Solid(9, 9, 9), X: 40));
        var bytes = new KraFixture { Width = 64, Height = 64, Layers = { layer } }.Build();

        using var kra = KraReader.Read(bytes);
        using var pixels = kra.Layers[0].Keyframes[0].Drawing.Decode(out var cropped);

        Assert.True(cropped);
        Assert.Equal(255, At(pixels, 63, 10).A);
    }

    // ---- masks ----------------------------------------------------------------------

    [Fact]
    public void AStaticFreeTransformMaskBecomesItsMatrix()
    {
        var layer = KraLayerFixture.Solid("Moved", 1, 1, 1);
        layer.Masks.Add(KraMaskFixture.Move(12, -5, cx: 32, cy: 32, scale: 2));
        var bytes = new KraFixture { Layers = { layer } }.Build();

        using var kra = KraReader.Read(bytes);

        var t = kra.Layers[0].Transform!;
        // The original centre goes to the transformed centre; a point 1 px to
        // its right goes 2 px to the right of that.
        Assert.Equal(32 + 12, t.A * 32 + t.B * 32 + t.Tx, 6);
        Assert.Equal(32 - 5, t.C * 32 + t.D * 32 + t.Ty, 6);
        Assert.Equal(2, t.A, 6);
        Assert.Equal(0, t.B, 6);
        Assert.Contains(kra.Notes, n => n.Contains("transform mask", StringComparison.Ordinal));
    }

    [Fact]
    public void AQuarterTurnTurnsTheWayKritaTurns()
    {
        // Krita's angles are clockwise on screen (y down), as Skia's are.
        var layer = KraLayerFixture.Solid("Turned", 1, 1, 1);
        layer.Masks.Add(KraMaskFixture.Move(0, 0, cx: 0, cy: 0, turn: Math.PI / 2));
        var bytes = new KraFixture { Layers = { layer } }.Build();

        using var kra = KraReader.Read(bytes);

        var t = kra.Layers[0].Transform!;
        // (1, 0) — right of the centre — goes below it.
        Assert.Equal(0, t.A * 1 + t.Tx, 6);
        Assert.Equal(1, t.C * 1 + t.Ty, 6);
    }

    [Fact]
    public void SelectionMasksAndHiddenMasksAreLeftBehindWithANote()
    {
        var layer = KraLayerFixture.Solid("Art", 1, 1, 1);
        layer.Masks.Add(new KraMaskFixture("selectionmask"));
        layer.Masks.Add(new KraMaskFixture("transparencymask", Visible: false));
        var bytes = new KraFixture { Layers = { layer } }.Build();

        using var kra = KraReader.Read(bytes);

        Assert.Null(kra.Layers[0].Transform);
        Assert.Equal(2, kra.Notes.Count);
    }

    [Fact]
    public void ReferenceImagesAreLeftBehindWithANote()
    {
        var bytes = new KraFixture
        {
            Layers = { new KraLayerFixture { Name = "Refs", NodeType = "referenceimages" }, KraLayerFixture.Solid("Art", 1, 1, 1) },
        }.Build();

        using var kra = KraReader.Read(bytes);

        Assert.Equal(["Art"], kra.Layers.Select(l => l.Name));
        Assert.Contains(kra.Notes, n => n.Contains("reference", StringComparison.Ordinal));
    }

    // ---- refusals ---------------------------------------------------------------------

    [Fact]
    public void EveryLayerKindLightboxCannotDrawIsRefusedByName()
    {
        var group = new KraLayerFixture { Name = "Faded", NodeType = "grouplayer", Opacity = 100 };
        group.Children.Add(KraLayerFixture.Solid("Inside", 1, 1, 1));
        var warped = KraLayerFixture.Solid("Warped", 1, 1, 1);
        warped.Masks.Add(new KraMaskFixture("transformmask", Config: "<transform_params><data mode=\"1\"><warp_transform/></data></transform_params>"));
        var masked = KraLayerFixture.Solid("Masked", 1, 1, 1);
        masked.Masks.Add(new KraMaskFixture("transparencymask"));
        var keyed = new KraLayerFixture { Name = "Fading" };
        keyed.Keyframes.Add(new KraKeyFixture(0, KraDrawingFixture.Solid(1, 1, 1)));
        keyed.ExtraChannels = " <channel name=\"opacity\"><keyframe time=\"0\" value=\"100\"/></channel>\n";
        var bytes = new KraFixture
        {
            Layers =
            {
                new KraLayerFixture { Name = "Levels", NodeType = "adjustmentlayer" },
                new KraLayerFixture { Name = "Gradient", NodeType = "generatorlayer" },
                new KraLayerFixture { Name = "Shapes", NodeType = "shapelayer" },
                new KraLayerFixture { Name = "Clone", NodeType = "clonelayer" },
                new KraLayerFixture { Name = "Linked", NodeType = "filelayer" },
                new KraLayerFixture { Name = "Deep", ColorSpace = "RGBA16", Still = KraDrawingFixture.Blank() },
                new KraLayerFixture { Name = "Weird", CompositeOp = "soft_light_svg", Still = KraDrawingFixture.Blank() },
                group, warped, masked, keyed,
            },
        }.Build();

        var refused = Assert.Throws<KraUnsupportedException>(() => KraReader.Read(bytes));

        var said = refused.Reasons.Select(r => r.ToString()).ToList();
        foreach (var (name, feature) in new[]
        {
            ("Levels", "filter layer"), ("Gradient", "fill layer"), ("Shapes", "vector layer"),
            ("Clone", "clone layer"), ("Linked", "file layer"), ("Deep", "RGBA16"),
            ("Weird", "soft_light_svg"), ("Faded", "opacity or blend"), ("Warped", "warp"),
            ("Masked", "transparency mask"), ("Fading", "animated opacity"),
        })
        {
            Assert.Contains(said, s => s.Contains($"\"{name}\"", StringComparison.Ordinal) && s.Contains(feature, StringComparison.Ordinal));
        }
        Assert.Equal(11, refused.Reasons.Count);
    }

    [Fact]
    public void EveryBlendModeTheReaderAcceptsIsOneLightboxHas()
    {
        // The reader's list and the App's map are two places; this holds them
        // together from the reader's side (KraImportTests holds the other).
        Assert.Equal(16, KraReader.BlendModes.Count);
        Assert.Contains("normal", KraReader.BlendModes);
    }

    // ---- inherit alpha (Q307) ------------------------------------------------------------

    [Fact]
    public void InheritAlphaIsReadFromTheSwitchedOffAlphaChannel()
    {
        var shade = KraLayerFixture.Solid("Shade", 1, 1, 1);
        shade.InheritAlpha = true;
        var bytes = new KraFixture { Layers = { shade, KraLayerFixture.Solid("Flat", 2, 2, 2) } }.Build();

        using var kra = KraReader.Read(bytes);

        Assert.False(kra.Layers[0].InheritAlpha);
        Assert.True(kra.Layers[1].InheritAlpha);
    }

    [Fact]
    public void AColourChannelSwitchedOffIsRefused()
    {
        var odd = KraLayerFixture.Solid("NoRed", 1, 1, 1);
        odd.ChannelFlags = "1011";

        var refused = Assert.Throws<KraUnsupportedException>(() => KraReader.Read(new KraFixture { Layers = { odd } }.Build()));

        Assert.Equal("NoRed", Assert.Single(refused.Reasons).LayerName);
    }

    [Fact]
    public void APremultipliedDecodeMatchesDrawingTheStraightOneOntoAPremultipliedCanvas()
    {
        var drawing = new KraDrawingFixture();
        drawing.Tiles.Add(new KraTileFixture(0, 0, (x, y) => ((byte)(x * 4), (byte)(y * 4), (byte)200, (byte)(x * 3 + y))));
        var bytes = new KraFixture { Width = 64, Height = 64, Layers = { new KraLayerFixture { Name = "A", Still = drawing } } }.Build();

        using var kra = KraReader.Read(bytes);
        var d = kra.Layers[0].Keyframes[0].Drawing;
        using var straight = d.Decode(out _);
        using var direct = d.Decode(out _, premultiplied: true);
        using var drawn = new SKBitmap(new SKImageInfo(64, 64, SKColorType.Rgba8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(drawn))
        {
            canvas.Clear(SKColors.Transparent);
            using var image = SKImage.FromBitmap(straight);
            canvas.DrawImage(image, 0, 0);
        }

        var worst = 0;
        var a = direct.GetPixelSpan();
        var b = drawn.GetPixelSpan();
        for (var i = 0; i < a.Length; i++) worst = Math.Max(worst, Math.Abs(a[i] - b[i]));
        Assert.True(worst <= 1, $"worst {worst}");
    }

    // ---- groups that are not pass-through --------------------------------------------

    [Fact]
    public void AnIsolatedGroupWithABlendInsideIsRefusedAndAPassThroughOneIsNot()
    {
        KraLayerFixture Group(bool passThrough)
        {
            var group = new KraLayerFixture { Name = passThrough ? "Open" : "Shut", NodeType = "grouplayer", PassThrough = passThrough };
            var shade = KraLayerFixture.Solid("Shade", 1, 1, 1);
            shade.CompositeOp = "multiply";
            group.Children.Add(shade);
            group.Children.Add(KraLayerFixture.Solid("Flat", 2, 2, 2));
            return group;
        }

        using (var open = KraReader.Read(new KraFixture { Layers = { Group(true) } }.Build()))
            Assert.Single(open.Layers);
        var refused = Assert.Throws<KraUnsupportedException>(() => KraReader.Read(new KraFixture { Layers = { Group(false) } }.Build()));
        var reason = Assert.Single(refused.Reasons);
        Assert.Equal("Shut", reason.LayerName);
        Assert.Contains("Pass Through", reason.Remedy);
    }

    [Fact]
    public void AnIsolatedGroupOfNormalLayersOpensAsAFolder()
    {
        // Normal layers composite the same inside an isolated group and out of
        // it — 191 of the owner's 192 groups are like this.
        var group = new KraLayerFixture { Name = "Plain", NodeType = "grouplayer" };
        group.Children.Add(KraLayerFixture.Solid("Line", 1, 1, 1));

        using var kra = KraReader.Read(new KraFixture { Layers = { group } }.Build());

        Assert.Equal(KraNodeKind.Group, Assert.Single(kra.Layers).Kind);
    }

    [Fact]
    public void ALongLayerNameIsCutBeforeItReachesAMessage()
    {
        var bytes = new KraFixture { Layers = { new KraLayerFixture { Name = new string('x', 5000), NodeType = "shapelayer" } } }.Build();

        var refused = Assert.Throws<KraUnsupportedException>(() => KraReader.Read(bytes));

        Assert.True(Assert.Single(refused.Reasons).LayerName!.Length <= 129);
    }
}
