using System.IO.Compression;
using Lightbox.App.Rendering;
using Lightbox.App.Services;
using Lightbox.Core.Documents;
using Lightbox.Core.Serialization;
using Lightbox.Import;
using Lightbox.Raster.Tests;
using SkiaSharp;

namespace Lightbox.App.Tests;

/// <summary>
/// A Krita animation becoming a document: every keyframe a drawing on the
/// timeline, held until the next, in Krita's layers and folders.
/// </summary>
public class KraImportTests(ITestOutputHelper output)
{
    private static SKBitmap Rendered(Doc doc, int frame)
    {
        using var cache = new FrameBitmapCache();
        using var image = SequenceExporter.RenderFrame(doc, cache, frame);
        var info = new SKImageInfo(image.Width, image.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        var bitmap = new SKBitmap(info);
        image.ReadPixels(info, bitmap.GetPixels(), info.RowBytes, 0, 0);
        return bitmap;
    }

    private static Doc Import(KraFixture fixture) => KraDocumentImport.Open(fixture.Build(), "Test").Document;

    // ---- timing ------------------------------------------------------------------

    [Fact]
    public void AKritaKeyframeHeldForSixFramesIsOneDrawingInSixCels()
    {
        var layer = new KraLayerFixture { Name = "Walk" };
        layer.Keyframes.Add(new KraKeyFixture(0, KraDrawingFixture.Solid(255, 0, 0)));
        layer.Keyframes.Add(new KraKeyFixture(6, KraDrawingFixture.Solid(0, 0, 255)));

        var doc = Import(new KraFixture { Range = (0, 11), Layers = { layer } });

        var cels = Assert.Single(doc.Scene.Layers).Cels;
        Assert.Equal(12, cels.Count);
        Assert.NotNull(cels[0].Frame);
        // Frames 1–5 hold frame 0's drawing: empty cels, the exposure sheet's
        // hold — not five more copies.
        Assert.All(cels.Skip(1).Take(5), c => Assert.Null(c.Frame));
        Assert.NotNull(cels[6].Frame);
        Assert.NotSame(cels[0].Frame, cels[6].Frame);

        using var held = Rendered(doc, 5);
        using var next = Rendered(doc, 6);
        Assert.Equal(255, held.GetPixel(10, 10).Red);
        Assert.Equal(255, next.GetPixel(10, 10).Blue);
    }

    [Fact]
    public void AClonedFrameIsTheSameDrawingInBothCels()
    {
        var a = KraDrawingFixture.Solid(255, 0, 0);
        var layer = new KraLayerFixture { Name = "Blink" };
        layer.Keyframes.Add(new KraKeyFixture(0, a));
        layer.Keyframes.Add(new KraKeyFixture(2, KraDrawingFixture.Solid(0, 255, 0)));
        layer.Keyframes.Add(new KraKeyFixture(4, a));

        var cels = Import(new KraFixture { Layers = { layer } }).Scene.Layers[0].Cels;

        Assert.Same(cels[0].Frame, cels[4].Frame);
    }

    [Fact]
    public void ABlankKeyframeEndsTheHoldWithAnEmptyDrawing()
    {
        var layer = new KraLayerFixture { Name = "Pop" };
        layer.Keyframes.Add(new KraKeyFixture(0, KraDrawingFixture.Solid(255, 0, 0)));
        layer.Keyframes.Add(new KraKeyFixture(3, KraDrawingFixture.Blank()));

        var doc = Import(new KraFixture { Layers = { layer } });

        var blank = doc.Scene.Layers[0].Cels[3].Frame!;
        Assert.Null(blank.PngBase64);
        Assert.Empty(blank.Strokes);
        using var after = Rendered(doc, 4);
        Assert.Equal(0, after.GetPixel(10, 10).Alpha);
    }

    [Fact]
    public void KritasRangeBecomesThePlaybackRangeAndEveryKeyframeArrives()
    {
        var layer = new KraLayerFixture { Name = "Long" };
        layer.Keyframes.Add(new KraKeyFixture(0, KraDrawingFixture.Solid(1, 1, 1)));
        layer.Keyframes.Add(new KraKeyFixture(30, KraDrawingFixture.Solid(2, 2, 2)));

        var scene = Import(new KraFixture { Fps = 12, Range = (4, 19), Layers = { layer } }).Scene;

        Assert.Equal(12, scene.Fps);
        Assert.Equal(31, scene.FrameCount); // the keyframe past the range is kept
        Assert.Equal(4, scene.PlaybackStart);
        Assert.Equal(19, scene.PlaybackEnd);
    }

    [Fact]
    public void ARangeCoveringTheWholeDocumentWritesNoRange()
    {
        var doc = Import(new KraFixture { Range = (0, 11), Layers = { KraLayerFixture.Solid("A", 1, 1, 1) } });

        Assert.Null(doc.Scene.PlaybackStart);
        var json = DocJson.Serialize(doc);
        Assert.DoesNotContain("\"playbackStart\"", json);
        Assert.DoesNotContain("\"playbackEnd\"", json);
    }

    [Fact]
    public void AStillLayerStandsForTheWholeSequence()
    {
        var walker = new KraLayerFixture { Name = "Walker" };
        walker.Keyframes.Add(new KraKeyFixture(0, KraDrawingFixture.Solid(255, 0, 0, x: 64)));
        var bg = new KraLayerFixture { Name = "Background", DefaultPixel = [0, 255, 0, 255] };

        var doc = Import(new KraFixture { Range = (0, 9), Layers = { walker, bg } });

        var background = doc.Scene.Layers[0];
        Assert.Equal("Background", background.Name);
        Assert.NotNull(background.Cels[0].Frame);
        using var last = Rendered(doc, 9);
        Assert.Equal(255, last.GetPixel(5, 5).Green);
    }

    // ---- the stack -----------------------------------------------------------------

    [Fact]
    public void FoldersComeAcrossNestedWithTheirLayersInside()
    {
        var inner = new KraLayerFixture { Name = "Face", NodeType = "grouplayer", Visible = false };
        inner.Children.Add(KraLayerFixture.Solid("Eyes", 1, 1, 1));
        var outer = new KraLayerFixture { Name = "Character", NodeType = "grouplayer", Collapsed = true };
        outer.Children.Add(inner);
        outer.Children.Add(KraLayerFixture.Solid("Body", 2, 2, 2));
        var empty = new KraLayerFixture { Name = "Later", NodeType = "grouplayer" };

        var scene = Import(new KraFixture { Layers = { empty, outer, KraLayerFixture.Solid("Paper", 9, 9, 9) } }).Scene;

        Assert.Equal(["Paper", "Body", "Eyes"], scene.Layers.Select(l => l.Name));
        var character = scene.LayerGroups.Single(g => g.Name == "Character");
        var face = scene.LayerGroups.Single(g => g.Name == "Face");
        Assert.True(character.Collapsed);
        Assert.False(face.Visible);
        Assert.Equal(character.Id, face.ParentId);
        Assert.Equal(face.Id, scene.Layers.Single(l => l.Name == "Eyes").GroupId);
        Assert.Equal(character.Id, scene.Layers.Single(l => l.Name == "Body").GroupId);
        Assert.Null(scene.Layers.Single(l => l.Name == "Paper").GroupId);
        Assert.Contains(scene.LayerGroups, g => g.Name == "Later");
    }

    [Fact]
    public void OpacityBlendVisibilityAndLockCarryOver()
    {
        var art = KraLayerFixture.Solid("Shade", 1, 1, 1);
        art.Opacity = 51;
        art.CompositeOp = "multiply";
        art.Visible = false;
        art.Locked = true;

        var layer = Import(new KraFixture { Layers = { art } }).Scene.Layers[0];

        Assert.Equal(0.2, layer.Opacity, 3);
        Assert.Equal(LayerBlendMode.Multiply, layer.BlendMode);
        Assert.False(layer.Visible);
        Assert.True(layer.Locked);
    }

    [Fact]
    public void EveryBlendModeTheReaderAcceptsHasAMapping()
    {
        Assert.All(KraReader.BlendModes, id => Assert.True(KraBlendMap.Maps(id), id));
        Assert.Equal(KraReader.BlendModes.Count, KraReader.BlendModes.Select(KraBlendMap.For).Distinct().Count());
    }

    [Fact]
    public void ATransformMaskIsBakedIntoTheDrawings()
    {
        var moved = new KraLayerFixture { Name = "Moved" };
        moved.Keyframes.Add(new KraKeyFixture(0, KraDrawingFixture.Solid(255, 0, 0)));
        moved.Keyframes.Add(new KraKeyFixture(1, KraDrawingFixture.Solid(0, 0, 255)));
        moved.Masks.Add(KraMaskFixture.Move(40, 20));

        var result = KraDocumentImport.Open(new KraFixture { Width = 128, Height = 128, Layers = { moved } }.Build(), "T");

        foreach (var (frame, channel) in new[] { (0, 0), (1, 2) })
        {
            using var r = Rendered(result.Document, frame);
            var inside = r.GetPixel(40 + 32, 20 + 32);
            Assert.Equal(255, channel == 0 ? inside.Red : inside.Blue);
            Assert.Equal(0, r.GetPixel(10, 10).Alpha);
        }
        Assert.Contains(result.Notes, n => n.Contains("transform mask", StringComparison.Ordinal));
    }

    [Fact]
    public void AnUnusedCapabilityWritesNoKey()
    {
        // A still Krita file adds nothing to the record a PSD import would not.
        var json = DocJson.Serialize(Import(new KraFixture { Range = null, Layers = { KraLayerFixture.Solid("A", 1, 1, 1) } }));

        Assert.DoesNotContain("\"playbackStart\"", json);
        Assert.DoesNotContain("\"motion\"", json);
        Assert.DoesNotContain("\"mask\"", json);
    }

    [Fact]
    public void TheDocumentRoundTripsThroughSaveAndLoad()
    {
        var layer = new KraLayerFixture { Name = "Walk" };
        layer.Keyframes.Add(new KraKeyFixture(0, KraDrawingFixture.Solid(255, 0, 0)));
        layer.Keyframes.Add(new KraKeyFixture(5, KraDrawingFixture.Solid(0, 0, 255)));
        var doc = Import(new KraFixture { Layers = { layer } });

        var back = DocJson.Deserialize(DocJson.Serialize(doc));

        using var before = Rendered(doc, 7);
        using var after = Rendered(back, 7);
        Assert.Equal(before.GetPixel(10, 10), after.GetPixel(10, 10));
    }

    // ---- reaching it ----------------------------------------------------------------

    [Fact]
    public void TheOpenDialogOffersKritaFilesAndRoutesThemByExtension()
    {
        Assert.Contains("*.kra", Lightbox.App.Views.MainWindow.KritaFileType.Patterns!);
        Assert.True(Lightbox.App.Views.MainWindow.IsKritaName(@"C:rt\ThePenitent.KRA"));
        Assert.False(Lightbox.App.Views.MainWindow.IsKritaName("walk.kra.lightbox.json"));
        Assert.False(Lightbox.App.Views.MainWindow.IsKritaName("backup.kra~"));
    }

    // ---- the owner's own file, local only (Q306) ------------------------------------

    /// <summary>
    /// The Penitent, from the owner's Downloads: three layers, two of them
    /// animated with six keyframes on uneven timing, a blank keyframe each, and
    /// drawings offset by whole canvases' worth of pixels. Not committed — the
    /// repository is public — so this runs where <c>LIGHTBOX_KRA_SAMPLE</c>
    /// points at it and is skipped everywhere else.
    /// </summary>
    [Fact]
    public void TheOwnersKritaFileOpensAndFrameZeroMatchesKritasOwnRender()
    {
        var path = Environment.GetEnvironmentVariable("LIGHTBOX_KRA_SAMPLE");
        Assert.SkipWhen(string.IsNullOrEmpty(path) || !File.Exists(path), "LIGHTBOX_KRA_SAMPLE is not set to a .kra on this machine.");

        var bytes = File.ReadAllBytes(path!);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var result = KraDocumentImport.Open(bytes, Path.GetFileNameWithoutExtension(path));
        output.WriteLine($"imported in {clock.ElapsedMilliseconds} ms; notes: {string.Join(" | ", result.Notes)}");
        var scene = result.Document.Scene;
        output.WriteLine($"{scene.Width}×{scene.Height}, {scene.FrameCount} frames at {scene.Fps} fps, "
            + $"range {scene.PlaybackStart}–{scene.PlaybackEnd}");
        foreach (var layer in scene.Layers)
        {
            var keys = layer.Cels.Select((c, i) => (c, i)).Where(x => x.c.Frame is not null)
                .Select(x => x.c.Frame!.PngBase64 is null ? $"{x.i}(blank)" : $"{x.i}");
            output.WriteLine($"  {layer.Name}: keys at {string.Join(", ", keys)}");
        }

        // Krita saves the composite of the frame it was on as mergedimage.png.
        using var zip = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
        using var mergedStream = new MemoryStream();
        zip.GetEntry("mergedimage.png")!.Open().CopyTo(mergedStream);
        using var merged = SKBitmap.Decode(mergedStream.ToArray()).Copy(SKColorType.Rgba8888);
        using var rendered = Rendered(result.Document, 0);

        Assert.Equal(merged.Width, rendered.Width);
        Assert.Equal(merged.Height, rendered.Height);
        long total = 0;
        var worst = 0;
        var a = merged.GetPixelSpan();
        var b = rendered.GetPixelSpan();
        for (var i = 0; i < a.Length; i++)
        {
            var d = Math.Abs(a[i] - b[i]);
            total += d;
            if (d > worst) worst = d;
        }
        var mean = (double)total / a.Length;
        output.WriteLine($"against Krita's own render: mean {mean:0.000} levels, worst {worst}");
        Assert.True(mean < 0.5, $"mean difference {mean:0.000} levels from Krita's render");
        Assert.True(worst <= 3, $"worst difference {worst} levels from Krita's render");
    }
}
