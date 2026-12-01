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
    public void AGroupsTransformMaskMovesEveryDrawingInsideIt()
    {
        // Where five of the owner's eight transform masks sit, and what the
        // first build of the reader walked past.
        var inner = new KraLayerFixture { Name = "Arm" };
        inner.Keyframes.Add(new KraKeyFixture(0, KraDrawingFixture.Solid(255, 0, 0)));
        inner.Masks.Add(KraMaskFixture.Move(10, 0));
        var group = new KraLayerFixture { Name = "Run", NodeType = "grouplayer", PassThrough = true };
        group.Children.Add(inner);
        group.Masks.Add(KraMaskFixture.Move(30, 20));

        var result = KraDocumentImport.Open(new KraFixture { Width = 160, Height = 128, Layers = { group } }.Build(), "T");

        using var r = Rendered(result.Document, 0);
        // The layer's own 10, then the group's 30 and 20.
        Assert.Equal(255, r.GetPixel(40 + 32, 20 + 32).Red);
        Assert.Equal(0, r.GetPixel(40 - 4, 20 + 32).Alpha);
        Assert.Equal(0, r.GetPixel(10 + 2, 32).Alpha);
    }

    [Fact]
    public void TheImagesGlobalSelectionIsLeftBehindWithANote()
    {
        var fixture = new KraFixture { Layers = { KraLayerFixture.Solid("A", 1, 1, 1) } };
        var bytes = fixture.Build();
        var main = System.Text.Encoding.UTF8.GetString(Extract(bytes, "maindoc.xml"))
            .Replace("  </layers>", "   <mask nodetype=\"selectionmask\" name=\"Selection Mask\" filename=\"sel\" visible=\"1\"/>\n  </layers>");
        var result = KraDocumentImport.Open(Replace(bytes, "maindoc.xml", System.Text.Encoding.UTF8.GetBytes(main)), "T");

        Assert.Contains(result.Notes, n => n.Contains("global selection", StringComparison.Ordinal));
    }

    private static byte[] Extract(byte[] kra, string entry)
    {
        using var zip = new ZipArchive(new MemoryStream(kra), ZipArchiveMode.Read);
        using var into = new MemoryStream();
        zip.GetEntry(entry)!.Open().CopyTo(into);
        return into.ToArray();
    }

    private static byte[] Replace(byte[] kra, string entry, byte[] content)
    {
        using var source = new ZipArchive(new MemoryStream(kra), ZipArchiveMode.Read);
        using var buffer = new MemoryStream();
        using (var target = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var e in source.Entries)
            {
                using var to = target.CreateEntry(e.FullName).Open();
                if (e.FullName == entry) to.Write(content);
                else e.Open().CopyTo(to);
            }
        }
        return buffer.ToArray();
    }

    // ---- inherit alpha (Q307) ----------------------------------------------------------

    /// <summary>A flat on the left half, and a shade over the whole canvas that inherits its alpha.</summary>
    private static (KraLayerFixture Flat, KraLayerFixture Shade) FlatAndShade()
    {
        var flat = new KraLayerFixture { Name = "Flat", Still = new KraDrawingFixture { Tiles = { new KraTileFixture(0, 0, (_, _) => (200, 200, 200, 255)) } } };
        var shade = new KraLayerFixture
        {
            Name = "Shade",
            InheritAlpha = true,
            Still = new KraDrawingFixture { Tiles = { new KraTileFixture(0, 0, (_, _) => (0, 0, 255, 255)), new KraTileFixture(64, 0, (_, _) => (0, 0, 255, 255)) } },
        };
        return (flat, shade);
    }

    [Fact]
    public void InheritAlphaAtTheTopOfAGroupStaysLiveAsAFolderShape()
    {
        var (flat, shade) = FlatAndShade();
        var group = new KraLayerFixture { Name = "Body", NodeType = "grouplayer" };
        group.Children.Add(shade);
        group.Children.Add(flat);

        var result = KraDocumentImport.Open(new KraFixture { Width = 128, Height = 64, Layers = { group } }.Build(), "T");

        var scene = result.Document.Scene;
        var folder = Assert.Single(scene.LayerGroups);
        Assert.Equal(scene.Layers.Single(l => l.Name == "Flat").Id, folder.ShapeLayerId);
        using var r = Rendered(result.Document, 0);
        Assert.Equal(255, r.GetPixel(10, 10).Blue);   // the shade, inside the flat
        Assert.Equal(0, r.GetPixel(100, 10).Alpha);   // and nowhere outside it
        Assert.Contains(result.Notes, n => n.Contains("stays live", StringComparison.Ordinal));
    }

    [Fact]
    public void InheritAlphaWithAPlainLayerAboveItIsBakedIntoTheDrawing()
    {
        var (flat, shade) = FlatAndShade();
        var line = new KraLayerFixture { Name = "Line", Still = new KraDrawingFixture { Tiles = { new KraTileFixture(64, 0, (x, _) => x == 10 ? ((byte)0, (byte)0, (byte)0, (byte)255) : ((byte)0, (byte)0, (byte)0, (byte)0)) } } };
        var group = new KraLayerFixture { Name = "Body", NodeType = "grouplayer" };
        group.Children.Add(line);   // top: a plain layer above the inherit-alpha one
        group.Children.Add(shade);
        group.Children.Add(flat);

        var result = KraDocumentImport.Open(new KraFixture { Width = 128, Height = 64, Layers = { group } }.Build(), "T");

        Assert.Null(Assert.Single(result.Document.Scene.LayerGroups).ShapeLayerId);
        using var r = Rendered(result.Document, 0);
        Assert.Equal(255, r.GetPixel(10, 10).Blue);         // the shade inside the flat
        Assert.Equal(0, r.GetPixel(100, 10).Alpha);         // cut outside it
        Assert.Equal(255, r.GetPixel(64 + 10, 10).Alpha);   // and the line above is not carved
        Assert.Contains(result.Notes, n => n.Contains("applied to the drawings", StringComparison.Ordinal));
    }

    [Fact]
    public void ABakedShadeIsSplitWhereTheLayerBeneathItChanges()
    {
        // The shade holds one drawing; the flat under it changes at frame 3.
        // Krita clips each frame to the flat it shows then, so the baked shade
        // needs a second drawing there — and only there.
        var flat = new KraLayerFixture { Name = "Flat" };
        flat.Keyframes.Add(new KraKeyFixture(0, new KraDrawingFixture { Tiles = { new KraTileFixture(0, 0, (_, _) => (200, 200, 200, 255)) } }));
        flat.Keyframes.Add(new KraKeyFixture(3, new KraDrawingFixture { Tiles = { new KraTileFixture(64, 0, (_, _) => (200, 200, 200, 255)) } }));
        var shade = new KraLayerFixture
        {
            Name = "Shade",
            InheritAlpha = true,
            Still = new KraDrawingFixture { Tiles = { new KraTileFixture(0, 0, (_, _) => (0, 0, 255, 255)), new KraTileFixture(64, 0, (_, _) => (0, 0, 255, 255)) } },
        };

        var doc = Import(new KraFixture { Width = 128, Height = 64, Range = (0, 5), Layers = { shade, flat } });

        var cels = doc.Scene.Layers.Single(l => l.Name == "Shade").Cels;
        Assert.Equal([0, 3], cels.Select((c, i) => (c, i)).Where(x => x.c.Frame is not null).Select(x => x.i));
        using var before = Rendered(doc, 2);
        using var after = Rendered(doc, 4);
        Assert.Equal(255, before.GetPixel(10, 10).Blue);
        Assert.Equal(0, before.GetPixel(100, 10).Alpha);    // nothing beneath on the right yet, so no shade
        Assert.Equal(255, after.GetPixel(100, 10).Blue);
        Assert.Equal(0, after.GetPixel(10, 10).Alpha);
    }

    [Fact]
    public void InheritAlphaAtTheTopLevelIsBaked()
    {
        var (flat, shade) = FlatAndShade();

        var result = KraDocumentImport.Open(new KraFixture { Width = 128, Height = 64, Layers = { shade, flat } }.Build(), "T");

        using var r = Rendered(result.Document, 0);
        Assert.Equal(0, r.GetPixel(100, 10).Alpha);
        Assert.Equal(255, r.GetPixel(10, 10).Blue);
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

    [Fact]
    public void TheRefusalListsFortyAndCountsTheRest()
    {
        var reasons = Enumerable.Range(0, 100)
            .Select(i => new KraUnsupported("a vector layer", $"L{i}", "convert it to a paint layer")).ToList();

        var (title, summary, detail) = KraDocumentImport.Refusal("Walk", reasons);

        Assert.Equal("Cannot open this Krita file", title);
        Assert.Contains("100 features", summary);
        Assert.Contains("step beside each one", summary);
        Assert.Equal(41, detail.Split("\n\n").Length);
        Assert.EndsWith("…and 60 more.", detail);
    }

    [Fact]
    public void ADamagedDrawingIsAFormatExceptionFromOpenNotAnAggregate()
    {
        // The decode runs in parallel; what reaches the caller is still the
        // format error Open promises.
        var layer = new KraLayerFixture { Name = "Broken" };
        layer.Keyframes.Add(new KraKeyFixture(0, KraDrawingFixture.Solid(1, 1, 1)));
        layer.Keyframes.Add(new KraKeyFixture(1, KraDrawingFixture.Solid(2, 2, 2)));
        var bytes = new KraFixture { Layers = { layer } }.Build();
        var damaged = Damage(bytes, "Fixture/layers/layer2.f2");

        var thrown = Assert.Throws<FormatException>(() => KraDocumentImport.Open(damaged, "T"));
        Assert.DoesNotContain("One or more errors", thrown.Message);
        Assert.StartsWith("LZF:", thrown.Message);
    }

    private static byte[] Damage(byte[] kra, string entry)
    {
        using var source = new ZipArchive(new MemoryStream(kra), ZipArchiveMode.Read);
        using var buffer = new MemoryStream();
        using (var target = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var e in source.Entries)
            {
                using var to = target.CreateEntry(e.FullName).Open();
                if (e.FullName == entry)
                    to.Write("VERSION 2\nTILEWIDTH 64\nTILEHEIGHT 64\nPIXELSIZE 4\nDATA 1\n0,0,LZF,3\n\u0001\u0020\u0000"u8);
                else e.Open().CopyTo(to);
            }
        }
        return buffer.ToArray();
    }

    // ---- the owner's own file, local only (Q306) ------------------------------------

    /// <summary>
    /// The owner's own files, local only (Q306): <c>LIGHTBOX_KRA_SAMPLE</c> names
    /// one or more <c>.kra</c> files separated by <c>;</c>, and the test is
    /// skipped where it is not set — on CI, always. Each file that opens is
    /// rendered at the frame Krita was on when it saved and compared with the
    /// <c>mergedimage.png</c> Krita wrote of that frame. A file Lightbox refuses
    /// is reported, not failed: a refusal is the importer working.
    /// </summary>
    /// <remarks>
    /// The Penitent was the first: three layers, two animated with six
    /// keyframes on uneven timing and a blank keyframe each, drawings offset by
    /// hundreds of pixels. The transform-mask files (RunHeavy, Jump, WallSlide)
    /// are what check the baked matrix against Krita's own render.
    /// </remarks>
    [Fact]
    public void TheOwnersKritaFilesOpenAndMatchKritasOwnRender()
    {
        var paths = (Environment.GetEnvironmentVariable("LIGHTBOX_KRA_SAMPLE") ?? "")
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(File.Exists).ToList();
        Assert.SkipWhen(paths.Count == 0, "LIGHTBOX_KRA_SAMPLE does not name a .kra on this machine.");

        var compared = 0;
        foreach (var path in paths)
        {
            var name = Path.GetFileNameWithoutExtension(path);
            var bytes = File.ReadAllBytes(path);
            KraImportResult result;
            int frame;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                using (var kra = KraReader.Read(bytes)) frame = kra.CurrentTime ?? 0;
                result = KraDocumentImport.Open(bytes, name);
            }
            catch (KraUnsupportedException refused)
            {
                output.WriteLine($"{name}: refused — {string.Join(" | ", refused.Reasons)}");
                continue;
            }
            var scene = result.Document.Scene;
            output.WriteLine($"{name}: {clock.ElapsedMilliseconds} ms, {scene.Width}×{scene.Height}, "
                + $"{scene.FrameCount} frames at {scene.Fps} fps, range {scene.PlaybackStart}–{scene.PlaybackEnd}; "
                + $"notes: {string.Join(" | ", result.Notes)}");
            foreach (var layer in scene.Layers)
            {
                var keys = layer.Cels.Select((c, i) => (c, i)).Where(x => x.c.Frame is not null)
                    .Select(x => x.c.Frame!.PngBase64 is null ? $"{x.i}(blank)" : $"{x.i}");
                output.WriteLine($"  {layer.Name}: keys at {string.Join(", ", keys)}");
            }

            using var zip = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
            using var mergedStream = new MemoryStream();
            zip.GetEntry("mergedimage.png")!.Open().CopyTo(mergedStream);
            using var merged = SKBitmap.Decode(mergedStream.ToArray()).Copy(SKColorType.Rgba8888);
            using var rendered = Rendered(result.Document, frame);
            if (Environment.GetEnvironmentVariable("LIGHTBOX_KRA_DUMP") is { Length: > 0 } dump)
            {
                Directory.CreateDirectory(dump);
                File.WriteAllBytes(Path.Combine(dump, name + ".lightbox.png"), Convert.FromBase64String(Lightbox.Raster.PngCodec.Encode(rendered)));
                File.WriteAllBytes(Path.Combine(dump, name + ".krita.png"), mergedStream.ToArray());
            }

            Assert.Equal(merged.Width, rendered.Width);
            Assert.Equal(merged.Height, rendered.Height);
            long total = 0;
            var worst = 0;
            var over8 = 0L;
            var a = merged.GetPixelSpan();
            var b = rendered.GetPixelSpan();
            for (var i = 0; i < a.Length; i++)
            {
                var d = Math.Abs(a[i] - b[i]);
                total += d;
                if (d > worst) worst = d;
                if (d > 8) over8++;
            }
            var mean = (double)total / a.Length;
            output.WriteLine($"  frame {frame} against Krita's own render: mean {mean:0.000} levels, worst {worst}, "
                + $"{over8 * 100.0 / a.Length:0.000}% of channels off by more than 8");
            // Set by breaking it (2026-12-01), on the owner's files: a group's
            // transform mask missed gave mean 1.1 / 1.1% (Jump) and 2.8 / 6.8%
            // (RunHeavy), an inherit-alpha layer drawn unclipped 0.44 / 0.45%
            // (Run-Idle). Correct imports came to at most 0.12 / 0.23%: a
            // baked transform resamples edges differently from Krita's filter,
            // and Krita's own picture carries its onion skins.
            Assert.True(mean < 0.3, $"{name}: mean difference {mean:0.000} levels from Krita's render");
            Assert.True(over8 * 1000 < a.Length * 3, $"{name}: {over8} channels differ by more than 8 levels");
            compared++;
        }
        Assert.True(compared > 0, "every named file was refused, so nothing was compared");
    }
}
