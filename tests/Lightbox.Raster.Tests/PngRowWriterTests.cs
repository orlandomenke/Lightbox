using Lightbox.Import.Unity;
using SkiaSharp;

namespace Lightbox.Raster.Tests;

/// <summary>
/// The row-at-a-time PNG writer write-back rewrites atlases with (Q300): what it
/// writes reads back byte-exact through both <see cref="PngRows"/> and Skia, and
/// the source file's colour chunks travel with it.
/// </summary>
public class PngRowWriterTests
{
    private static byte[] Noise(int w, int h, int seed)
    {
        var rng = new Random(seed);
        var px = new byte[w * h * 4];
        rng.NextBytes(px);
        // Some flat runs too, so every filter gets chosen somewhere.
        for (var i = 0; i < px.Length / 3; i++) px[i] = (byte)(i / 97);
        return px;
    }

    private static byte[] Write(int w, int h, byte[] px, IEnumerable<PngChunk>? chunks = null)
    {
        var ms = new MemoryStream();
        using (var writer = new PngRowWriter(ms, w, h, chunks))
        {
            for (var y = 0; y < h; y++) writer.WriteRow(px.AsSpan(y * w * 4, w * 4));
            writer.Finish();
        }
        return ms.ToArray();
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(37, 23)]
    [InlineData(700, 300)] // past one IDAT chunk
    public void RowsComeBackExactThroughTheRowReader(int w, int h)
    {
        var px = Noise(w, h, w * 31 + h);
        var file = Write(w, h, px);

        using var rows = PngRows.Open(new MemoryStream(file), "t.png");
        Assert.Equal((w, h), (rows.Width, rows.Height));
        var row = new byte[w * 4];
        for (var y = 0; y < h; y++)
        {
            Assert.True(rows.ReadRow(row));
            Assert.True(row.AsSpan().SequenceEqual(px.AsSpan(y * w * 4, w * 4)), $"row {y}");
        }
        rows.VerifyChunk();
    }

    [Fact]
    public void SkiaReadsTheSamePixels()
    {
        const int w = 64, h = 40;
        var px = Noise(w, h, 7);
        using var codec = SKCodec.Create(new MemoryStream(Write(w, h, px)));
        var info = new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        using var bmp = new SKBitmap(info);
        Assert.Equal(SKCodecResult.Success, codec.GetPixels(info, bmp.GetPixels()));
        var back = new byte[w * h * 4];
        System.Runtime.InteropServices.Marshal.Copy(bmp.GetPixels(), back, 0, back.Length);
        Assert.Equal(px, back);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(37, 23)]
    [InlineData(700, 300)] // past one IDAT chunk
    public void AnRgbImageIsWrittenAsRgbAndComesBackExact(int w, int h)
    {
        // A sheet that came in RGB goes back out RGB (Q312): rows are handed
        // over as RGBA, the way the reader gives them, and the alpha is dropped.
        var px = Noise(w, h, w * 7 + h);
        for (var i = 3; i < px.Length; i += 4) px[i] = 255;
        var ms = new MemoryStream();
        using (var writer = new PngRowWriter(ms, w, h, alpha: false))
        {
            for (var y = 0; y < h; y++) writer.WriteRow(px.AsSpan(y * w * 4, w * 4));
            writer.Finish();
        }
        var file = ms.ToArray();

        Assert.Equal(2, file[25]); // colour type 2: truecolour, no alpha
        using var rows = PngRows.Open(new MemoryStream(file), "t.png");
        Assert.False(rows.HasAlpha);
        var row = new byte[w * 4];
        for (var y = 0; y < h; y++)
        {
            Assert.True(rows.ReadRow(row));
            Assert.True(row.AsSpan().SequenceEqual(px.AsSpan(y * w * 4, w * 4)), $"row {y}");
        }
        rows.VerifyChunk();

        using var codec = SKCodec.Create(new MemoryStream(file));
        var info = new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        using var bmp = new SKBitmap(info);
        Assert.Equal(SKCodecResult.Success, codec.GetPixels(info, bmp.GetPixels()));
        var back = new byte[w * h * 4];
        System.Runtime.InteropServices.Marshal.Copy(bmp.GetPixels(), back, 0, back.Length);
        Assert.Equal(px, back);
    }

    [Fact]
    public void AnRgbImageRefusesARowWithTransparencyRatherThanDroppingIt()
    {
        using var writer = new PngRowWriter(new MemoryStream(), 2, 1, alpha: false);
        Assert.Throws<ArgumentException>(() => writer.WriteRow([1, 2, 3, 255, 4, 5, 6, 254]));
    }

    [Fact]
    public void ChunksBeforeTheImageAreKeptInOrder()
    {
        PngChunk[] chunks = [new("sRGB", [0]), new("gAMA", [0, 0, 0xB1, 0x8F]), new("pHYs", [0, 0, 0x0B, 0x13, 0, 0, 0x0B, 0x13, 1])];
        var file = Write(4, 4, Noise(4, 4, 1), chunks);

        using var rows = PngRows.Open(new MemoryStream(file), "t.png", keepChunks: true);
        Assert.Equal(chunks.Select(c => c.Type), rows.Chunks.Select(c => c.Type));
        Assert.All(chunks.Zip(rows.Chunks), pair => Assert.Equal(pair.First.Data, pair.Second.Data));
    }

    [Fact]
    public void AnUnfinishedImageCannotBeClosed()
    {
        using var writer = new PngRowWriter(new MemoryStream(), 4, 4);
        writer.WriteRow(new byte[16]);
        Assert.Throws<InvalidOperationException>(writer.Finish);
    }
}
