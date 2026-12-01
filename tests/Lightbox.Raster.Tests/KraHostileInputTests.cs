using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using Lightbox.Import;

namespace Lightbox.Raster.Tests;

/// <summary>
/// A .kra is a zip of attacker-shaped XML and an LZF stream: every length in it
/// can lie. Each lie must end in a <see cref="FormatException"/> — never an
/// out-of-range read, an allocation the size of the lie, a hang, or a fetch.
/// </summary>
public class KraHostileInputTests
{
    private static void Refused(byte[] bytes)
    {
        var clock = Stopwatch.StartNew();
        Assert.Throws<FormatException>(() =>
        {
            using var kra = KraReader.Read(bytes);
            foreach (var layer in kra.PaintLayers())
            foreach (var key in layer.Keyframes)
            {
                _ = key.Drawing.IsBlank;
                key.Drawing.Decode(out _).Dispose();
            }
        });
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), $"took {clock.Elapsed}");
    }

    private static byte[] WithPixels(byte[] pixelFile, int width = 64, int height = 64)
    {
        var fixture = new KraFixture { Width = width, Height = height, Layers = { KraLayerFixture.Solid("A", 1, 1, 1) } };
        var bytes = fixture.Build();
        return Replace(bytes, "Fixture/layers/layer2", pixelFile);
    }

    private static byte[] Replace(byte[] kra, string entry, byte[] content)
    {
        using var source = new ZipArchive(new MemoryStream(kra), ZipArchiveMode.Read);
        using var buffer = new MemoryStream();
        using (var target = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var e in source.Entries)
            {
                var copy = target.CreateEntry(e.FullName);
                using var to = copy.Open();
                if (e.FullName == entry) to.Write(content);
                else e.Open().CopyTo(to);
            }
        }
        return buffer.ToArray();
    }

    private static byte[] Header(int count) =>
        Encoding.ASCII.GetBytes($"VERSION 2\nTILEWIDTH 64\nTILEHEIGHT 64\nPIXELSIZE 4\nDATA {count}\n");

    private static byte[] Cat(params byte[][] parts) => parts.SelectMany(p => p).ToArray();

    // ---- the archive ------------------------------------------------------------

    [Fact]
    public void BytesThatAreNotAZipAreRefused() => Refused(Encoding.ASCII.GetBytes("not a zip at all"));

    [Fact]
    public void AZipWithNoMainDocIsRefused()
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true)) zip.CreateEntry("mimetype");
        Refused(buffer.ToArray());
    }

    [Fact]
    public void AMainDocThatInflatesPastItsLimitIsRefusedWithoutReadingIt()
    {
        // 20 MB of spaces deflates to a few kB: the declared size is refused
        // first, and the bounded read would stop it if the size lied.
        var fixture = new KraFixture { MainDoc = new string(' ', 20 * 1024 * 1024) };
        Refused(fixture.Build());
    }

    [Fact]
    public void ADoctypeIsNeverFetchedOrExpanded()
    {
        // An external entity and an entity-expansion bomb: with DTDs ignored the
        // entities are undefined, so the document is malformed — refused, and
        // nothing is fetched.
        var fixture = new KraFixture
        {
            MainDoc = """
                <?xml version="1.0"?>
                <!DOCTYPE DOC [
                  <!ENTITY ext SYSTEM "http://127.0.0.1:9/never">
                  <!ENTITY a "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa">
                  <!ENTITY b "&a;&a;&a;&a;&a;&a;&a;&a;&a;&a;&a;&a;&a;&a;&a;&a;">
                  <!ENTITY c "&b;&b;&b;&b;&b;&b;&b;&b;&b;&b;&b;&b;&b;&b;&b;&b;">
                ]>
                <DOC xmlns="http://www.calligra.org/DTD/krita"><IMAGE name="&ext;&c;" width="64" height="64"><layers/></IMAGE></DOC>
                """,
        };
        Refused(fixture.Build());
    }

    [Fact]
    public void AHugeCanvasIsRefusedBeforeAnyPixelExists()
    {
        Refused(new KraFixture { Width = 30000, Height = 30000, Layers = { KraLayerFixture.Solid("A", 1, 1, 1) } }.Build());
        Refused(new KraFixture { Width = 0, Height = 10 }.Build());
    }

    [Fact]
    public void GroupsNestedPastTheLimitAreRefused()
    {
        var top = new KraLayerFixture { Name = "g0", NodeType = "grouplayer" };
        var at = top;
        for (var i = 1; i < 200; i++)
        {
            var next = new KraLayerFixture { Name = $"g{i}", NodeType = "grouplayer" };
            at.Children.Add(next);
            at = next;
        }
        Refused(new KraFixture { Layers = { top } }.Build());
    }

    [Fact]
    public void AKeyframePastTheEndOfAnyTimelineIsRefused()
    {
        var layer = new KraLayerFixture { Name = "Far" };
        layer.Keyframes.Add(new KraKeyFixture(int.MaxValue, KraDrawingFixture.Solid(1, 1, 1)));
        Refused(new KraFixture { Layers = { layer } }.Build());
    }

    [Fact]
    public void APlayRangeThatRunsBackwardsIsRefused() =>
        Refused(new KraFixture { Range = (10, 2), Layers = { KraLayerFixture.Solid("A", 1, 1, 1) } }.Build());

    [Fact]
    public void ADrawingNamedButNotInTheArchiveIsRefused()
    {
        var bytes = new KraFixture { Layers = { KraLayerFixture.Solid("A", 1, 1, 1) } }.Build();
        Refused(Replace(bytes, "maindoc.xml", Encoding.UTF8.GetBytes(
            Encoding.UTF8.GetString(Extract(bytes, "maindoc.xml")).Replace("filename=\"layer2\"", "filename=\"../../../Windows/win.ini\""))));
    }

    private static byte[] Extract(byte[] kra, string entry)
    {
        using var zip = new ZipArchive(new MemoryStream(kra), ZipArchiveMode.Read);
        using var into = new MemoryStream();
        zip.GetEntry(entry)!.Open().CopyTo(into);
        return into.ToArray();
    }

    // ---- the pixel file ------------------------------------------------------------

    [Fact]
    public void ATileCountPastWhatTheCanvasHoldsIsRefusedBeforeReading() =>
        Refused(WithPixels(Header(int.MaxValue)));

    [Fact]
    public void MoreTilesThanTheCanvasCouldHoldAreRefusedEvenWhenEveryOneIsReal()
    {
        // A 64×64 canvas allows 1024 tiles (its floor). 1025 well-formed tiles
        // stacked on one spot read cleanly one by one; only the bound refuses
        // them — so this is the test that fails without it.
        var drawing = new KraDrawingFixture();
        for (var i = 0; i < 1025; i++) drawing.Tiles.Add(new KraTileFixture(0, 0, (_, _) => (1, 2, 3, 255)));
        Refused(WithPixels(KraFixture.Tiles(drawing)));
    }

    [Fact]
    public void ANegativeTileCountIsRefused() => Refused(WithPixels(Header(-1)));

    [Fact]
    public void ATileLengthThatRunsPastTheFileIsRefused() =>
        Refused(WithPixels(Cat(Header(1), Encoding.ASCII.GetBytes("0,0,LZF,99999\n"), [1, 0])));

    [Fact]
    public void AHeaderWithNoLineEndIsRefused() =>
        Refused(WithPixels(Encoding.ASCII.GetBytes("VERSION 2" + new string('9', 10_000))));

    [Fact]
    public void ADifferentTileSizeOrDepthIsRefused()
    {
        Refused(WithPixels(Encoding.ASCII.GetBytes("VERSION 2\nTILEWIDTH 32\nTILEHEIGHT 64\nPIXELSIZE 4\nDATA 0\n")));
        Refused(WithPixels(Encoding.ASCII.GetBytes("VERSION 2\nTILEWIDTH 64\nTILEHEIGHT 64\nPIXELSIZE 8\nDATA 0\n")));
    }

    [Fact]
    public void ACompressionOtherThanLzfIsRefused() =>
        Refused(WithPixels(Cat(Header(1), Encoding.ASCII.GetBytes("0,0,ZSTD,2\n"), [1, 0])));

    [Fact]
    public void ARawTileOfTheWrongSizeIsRefused() =>
        Refused(WithPixels(Cat(Header(1), Encoding.ASCII.GetBytes("0,0,LZF,3\n"), [0, 1, 2])));

    [Fact]
    public void AnLzfReferenceBeforeTheStartIsRefused() =>
        // A reference as the very first thing: nothing behind it to copy.
        Refused(WithPixels(Cat(Header(1), Encoding.ASCII.GetBytes("0,0,LZF,3\n"), [1, 1 << 5, 0])));

    [Fact]
    public void AnLzfStreamThatUnpacksPastATileIsRefused()
    {
        // A literal, then references of 264 bytes each, 70 of them: 18 kB for a
        // 16 kB tile.
        var stream = new List<byte> { 0, 0 };
        for (var i = 0; i < 70; i++) stream.AddRange([7 << 5, 255, 0]);
        Refused(WithPixels(Cat(Header(1), Encoding.ASCII.GetBytes($"0,0,LZF,{stream.Count}\n"), [.. stream])));
    }

    [Fact]
    public void AnLzfStreamThatStopsShortIsRefused() =>
        Refused(WithPixels(Cat(Header(1), Encoding.ASCII.GetBytes("0,0,LZF,3\n"), [1, 0, 0])));

    [Fact]
    public void TileCoordinatesNearTheLimitsOfAnIntDoNotOverflow()
    {
        // Far off the canvas either way: dropped, never wrapped round onto it.
        var tile = KraFixture.Tiles(new KraDrawingFixture { Tiles = { new KraTileFixture(int.MaxValue - 10, int.MinValue + 10, (_, _) => (1, 1, 1, 255)) } });
        var layer = new KraLayerFixture { Name = "Far" };
        layer.Keyframes.Add(new KraKeyFixture(0, KraDrawingFixture.Blank(), X: int.MaxValue, Y: int.MinValue));
        var bytes = Replace(new KraFixture { Width = 64, Height = 64, Layers = { layer } }.Build(), "Fixture/layers/layer2", tile);

        using var kra = KraReader.Read(bytes);
        using var pixels = kra.Layers[0].Keyframes[0].Drawing.Decode(out var cropped);

        Assert.True(cropped);
        Assert.Equal(0, pixels.GetPixel(0, 0).Alpha);
    }

    [Fact]
    public void ADefaultPixelOfTheWrongSizeIsRefused()
    {
        var bytes = new KraFixture { Layers = { KraLayerFixture.Solid("A", 1, 1, 1) } }.Build();
        Refused(Replace(bytes, "Fixture/layers/layer2.defaultpixel", [1, 2, 3]));
    }

    [Fact]
    public void ATransformMaskThatFlattensTheLayerIsRefused()
    {
        var layer = KraLayerFixture.Solid("Flat", 1, 1, 1);
        layer.Masks.Add(KraMaskFixture.Move(0, 0, scale: 0));
        var refused = Assert.Throws<KraUnsupportedException>(() => KraReader.Read(new KraFixture { Layers = { layer } }.Build()));
        Assert.Contains("flattens", Assert.Single(refused.Reasons).Feature);
    }

    // ---- what the parts add up to (sensitivity-guardian, on review) -----------------

    [Fact]
    public void MoreLayersThanTheBudgetAreRefused()
    {
        var fixture = new KraFixture { Width = 8, Height = 8, Range = null };
        for (var i = 0; i <= KraReader.MaxLayers; i++)
            fixture.Layers.Add(new KraLayerFixture { Name = $"L{i}", Still = KraDrawingFixture.Blank() });
        Refused(fixture.Build());
    }

    [Fact]
    public void LayersTimesFramesPastTheBudgetIsRefusedBeforeAnyCelExists()
    {
        // Thirty blank layers are nothing; over a hundred thousand frames they
        // are three million cels.
        var fixture = new KraFixture { Width = 8, Height = 8, Range = (0, KraReader.MaxFrame) };
        for (var i = 0; i < 30; i++)
            fixture.Layers.Add(new KraLayerFixture { Name = $"L{i}", Still = KraDrawingFixture.Blank() });
        Refused(fixture.Build());
    }

    [Fact]
    public void DrawingsTimesTheCanvasPastTheBudgetIsRefusedBeforeAnyIsDecoded()
    {
        // Fifty distinct drawings on a 20000-pixel canvas: the file is a few
        // kilobytes, the decode would be twenty billion pixels.
        var layer = new KraLayerFixture { Name = "Many", DefaultPixel = [0, 0, 0, 255] };
        for (var i = 0; i < 50; i++) layer.Keyframes.Add(new KraKeyFixture(i, KraDrawingFixture.Blank()));
        Refused(new KraFixture { Width = 20000, Height = 20000, Range = (0, 49), Layers = { layer } }.Build());
    }
}
