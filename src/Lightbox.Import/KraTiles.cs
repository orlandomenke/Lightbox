using System.Globalization;
using System.Text;
using SkiaSharp;

namespace Lightbox.Import;

/// <summary>
/// Krita's tiled pixel file: the format of every <c>layers/layerN</c> and
/// <c>layers/layerN.fK</c> entry in a <c>.kra</c>.
/// </summary>
/// <remarks>
/// <para>
/// <b>What the file is</b>, as Krita 5 writes it and as checked against the
/// owner's own files (2026-12-01): five text lines — <c>VERSION 2</c>,
/// <c>TILEWIDTH 64</c>, <c>TILEHEIGHT 64</c>, <c>PIXELSIZE 4</c>,
/// <c>DATA n</c> — then <c>n</c> tiles, each a line <c>x,y,LZF,length</c> and
/// <c>length</c> bytes. The first of those bytes says whether the rest is LZF
/// (1) or raw (0); unpacked, a tile is 64×64 pixels stored <b>planar</b> —
/// every blue byte, then every green, red and alpha — straight (not
/// premultiplied) alpha. Anything a tile does not cover is the layer's
/// <c>.defaultpixel</c>, four bytes in the same BGRA order.
/// </para>
/// <para>
/// <b>Where a tile lands</b> is its own x,y plus the offset of the keyframe that
/// names the file. The layer element's own <c>x</c>/<c>y</c> are where the
/// current frame happened to sit when Krita saved, and are ignored for an
/// animated layer: composited that way, the Penitent's frame 0 matches Krita's
/// <c>mergedimage.png</c> to within one level, and either other reading misses
/// by whole drawings.
/// </para>
/// <para>
/// <b>Everything here is a length a file can lie about</b>, so every read and
/// every write is checked, and a lie is a <see cref="FormatException"/>.
/// </para>
/// </remarks>
public static class KraTiles
{
    public const int TileSide = 64;

    private const int PixelSize = 4;

    private const int TileBytes = TileSide * TileSide * PixelSize;

    /// <summary>
    /// The most a stored tile may take. LZF can grow incompressible input by a
    /// byte in 32; twice a tile is far past that and far short of a problem.
    /// </summary>
    private const int MaxStoredTile = TileBytes * 2;

    /// <summary>A header or tile line is a few dozen characters; this is generous.</summary>
    private const int MaxLine = 128;

    /// <summary>
    /// Read a pixel file onto a canvas-sized, straight-alpha RGBA bitmap at an
    /// offset. Tiles off the canvas are dropped, and <paramref name="cropped"/>
    /// says so.
    /// </summary>
    /// <param name="defaultPixel">
    /// The layer's <c>.defaultpixel</c> (BGRA), or null for transparent.
    /// </param>
    /// <param name="maxTiles">
    /// How many tiles one drawing may hold — a bound set from the canvas, so a
    /// file claiming a billion tiles is refused before any is read.
    /// </param>
    public static SKBitmap Decode(
        byte[] file, byte[]? defaultPixel, int canvasWidth, int canvasHeight,
        int offsetX, int offsetY, int maxTiles, out bool cropped, bool premultiplied = false)
    {
        cropped = false;
        var pos = 0;
        Expect(file, ref pos, "VERSION", 2);
        Expect(file, ref pos, "TILEWIDTH", TileSide);
        Expect(file, ref pos, "TILEHEIGHT", TileSide);
        Expect(file, ref pos, "PIXELSIZE", PixelSize);
        var count = Header(file, ref pos, "DATA");
        if (count < 0 || count > maxTiles)
            throw new FormatException($"Krita: a drawing claims {count} tiles, more than its canvas could hold.");

        var info = new SKImageInfo(canvasWidth, canvasHeight, SKColorType.Rgba8888,
            premultiplied ? SKAlphaType.Premul : SKAlphaType.Unpremul);
        var bitmap = new SKBitmap(info);
        try
        {
            var pixels = bitmap.GetPixelSpan();
            Fill(pixels, defaultPixel, premultiplied);

            var tile = new byte[TileBytes];
            for (var i = 0; i < count; i++)
            {
                var line = Line(file, ref pos);
                var parts = line.Split(',');
                if (parts.Length != 4 || parts[2] != "LZF")
                    throw new FormatException("Krita: a tile header is not x,y,LZF,length.");
                var x = Int(parts[0]);
                var y = Int(parts[1]);
                var length = Int(parts[3]);
                if (length < 1 || length > MaxStoredTile || length > file.Length - pos)
                    throw new FormatException("Krita: a tile's length runs past the file.");

                var stored = file.AsSpan(pos, length);
                pos += length;
                if (stored[0] == 1)
                {
                    if (Lzf.Decompress(stored[1..], tile) != TileBytes)
                        throw new FormatException("Krita: a tile unpacked to the wrong size.");
                }
                else if (stored[0] == 0 && length - 1 == TileBytes)
                {
                    stored[1..].CopyTo(tile);
                }
                else
                {
                    throw new FormatException("Krita: a tile is neither packed nor a whole raw tile.");
                }

                // Widened before adding: an offset and a coordinate can each be
                // near int.MaxValue in a hostile file.
                long left = (long)x + offsetX, top = (long)y + offsetY;
                if (!Place(tile, pixels, canvasWidth, canvasHeight, left, top, premultiplied)) cropped = true;
            }
            return bitmap;
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Whether a pixel file holds no tile at all — the 56-byte file Krita writes
    /// for a blank keyframe. Reads the header only.
    /// </summary>
    public static bool HasNoTiles(byte[] file)
    {
        var pos = 0;
        Expect(file, ref pos, "VERSION", 2);
        Expect(file, ref pos, "TILEWIDTH", TileSide);
        Expect(file, ref pos, "TILEHEIGHT", TileSide);
        Expect(file, ref pos, "PIXELSIZE", PixelSize);
        return Header(file, ref pos, "DATA") == 0;
    }

    private static void Fill(Span<byte> pixels, byte[]? bgra, bool premultiplied)
    {
        if (bgra is null || bgra[3] == 0)
        {
            pixels.Clear();
            return;
        }
        var a = bgra[3];
        Span<byte> rgba = premultiplied
            ? [Mul(bgra[2], a), Mul(bgra[1], a), Mul(bgra[0], a), a]
            : [bgra[2], bgra[1], bgra[0], a];
        for (var i = 0; i < pixels.Length; i += 4) rgba.CopyTo(pixels.Slice(i, 4));
    }

    /// <summary>
    /// Copy one planar BGRA tile into the interleaved RGBA canvas, clipped.
    /// Returns false when any of it fell off the canvas.
    /// </summary>
    /// <summary>Skia's own premultiply rounding, so this matches drawing straight pixels onto a premultiplied canvas.</summary>
    private static byte Mul(byte c, byte a)
    {
        var p = c * a + 128;
        return (byte)((p + (p >> 8)) >> 8);
    }

    private static bool Place(byte[] tile, Span<byte> canvas, int width, int height, long left, long top, bool premultiplied)
    {
        var x0 = Math.Max(left, 0);
        var y0 = Math.Max(top, 0);
        var x1 = Math.Min(left + TileSide, width);
        var y1 = Math.Min(top + TileSide, height);
        var whole = x0 == left && y0 == top && x1 == left + TileSide && y1 == top + TileSide;
        if (x1 <= x0 || y1 <= y0) return IsClear(tile);

        const int plane = TileSide * TileSide;
        for (var cy = y0; cy < y1; cy++)
        {
            var ty = (int)(cy - top);
            var row = canvas.Slice((int)((cy * width + x0) * 4), (int)(x1 - x0) * 4);
            for (var cx = x0; cx < x1; cx++)
            {
                var t = ty * TileSide + (int)(cx - left);
                var o = (int)(cx - x0) * 4;
                var a = tile[3 * plane + t];
                if (premultiplied)
                {
                    row[o] = Mul(tile[2 * plane + t], a);
                    row[o + 1] = Mul(tile[plane + t], a);
                    row[o + 2] = Mul(tile[t], a);
                }
                else
                {
                    row[o] = tile[2 * plane + t];
                    row[o + 1] = tile[plane + t];
                    row[o + 2] = tile[t];
                }
                row[o + 3] = a;
            }
        }
        return whole || IsClearOutside(tile, left, top, x0, y0, x1, y1);
    }

    /// <summary>Whether a tile is fully transparent, so dropping it loses nothing.</summary>
    private static bool IsClear(byte[] tile)
    {
        const int plane = TileSide * TileSide;
        return tile.AsSpan(3 * plane, plane).IndexOfAnyExcept((byte)0) < 0;
    }

    /// <summary>Whether the part of a tile that fell off the canvas was transparent.</summary>
    private static bool IsClearOutside(byte[] tile, long left, long top, long x0, long y0, long x1, long y1)
    {
        const int plane = TileSide * TileSide;
        for (var ty = 0; ty < TileSide; ty++)
        {
            var cy = top + ty;
            for (var tx = 0; tx < TileSide; tx++)
            {
                var cx = left + tx;
                if (cx >= x0 && cx < x1 && cy >= y0 && cy < y1) continue;
                if (tile[3 * plane + ty * TileSide + tx] != 0) return false;
            }
        }
        return true;
    }

    private static void Expect(byte[] file, ref int pos, string key, int value)
    {
        if (Header(file, ref pos, key) != value)
            throw new FormatException($"Krita: {key} is not {value}; this build reads 8-bit RGBA tiles of 64.");
    }

    private static int Header(byte[] file, ref int pos, string key)
    {
        var line = Line(file, ref pos);
        var space = line.IndexOf(' ');
        if (space < 0 || line[..space] != key)
            throw new FormatException($"Krita: expected {key} in a pixel file's header.");
        return Int(line[(space + 1)..]);
    }

    private static string Line(byte[] file, ref int pos)
    {
        var end = Array.IndexOf(file, (byte)'\n', pos, Math.Min(MaxLine, file.Length - pos));
        if (end < 0) throw new FormatException("Krita: a pixel file's header is cut short.");
        var line = Encoding.ASCII.GetString(file, pos, end - pos);
        pos = end + 1;
        return line;
    }

    private static int Int(string text) =>
        int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value)
            ? value
            : throw new FormatException($"Krita: \"{(text.Length > 16 ? text[..16] : text)}\" is not a number.");
}

/// <summary>
/// LZF, the compression in Krita's tiles: literal runs and back-references
/// into what has already been written.
/// </summary>
public static class Lzf
{
    /// <summary>
    /// Unpack <paramref name="source"/> into <paramref name="target"/>, returning
    /// how much was written. A back-reference before the start, or output past
    /// the end, is a <see cref="FormatException"/> rather than a read or write
    /// outside either buffer.
    /// </summary>
    public static int Decompress(ReadOnlySpan<byte> source, Span<byte> target)
    {
        int i = 0, o = 0;
        while (i < source.Length)
        {
            int control = source[i++];
            if (control < 32)
            {
                var run = control + 1;
                if (run > source.Length - i || run > target.Length - o)
                    throw new FormatException("LZF: a literal run overflows.");
                source.Slice(i, run).CopyTo(target[o..]);
                i += run;
                o += run;
                continue;
            }

            var length = control >> 5;
            if (length == 7)
            {
                if (i >= source.Length) throw new FormatException("LZF: a length is cut short.");
                length += source[i++];
            }
            length += 2;
            if (i >= source.Length) throw new FormatException("LZF: a reference is cut short.");
            var back = ((control & 0x1f) << 8) + source[i++] + 1;
            var from = o - back;
            if (from < 0) throw new FormatException("LZF: a reference points before the start.");
            if (length > target.Length - o) throw new FormatException("LZF: a reference overflows.");
            // Byte by byte: a reference may overlap what it is writing.
            for (var k = 0; k < length; k++) target[o++] = target[from++];
        }
        return o;
    }
}
