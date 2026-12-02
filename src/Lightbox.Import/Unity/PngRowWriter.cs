using System.Buffers.Binary;
using System.IO.Compression;

namespace Lightbox.Import.Unity;

/// <summary>
/// Writes an 8-bit RGBA or RGB PNG one row at a time, top to bottom — the other half of
/// <see cref="PngRows"/>, so a game atlas can be rewritten without ever holding
/// it whole (Q300 write-back, Q301).
/// </summary>
/// <remarks>
/// <para>
/// <b>From the PNG specification (W3C, second edition):</b> colour type 6 (or
/// 2, for a sheet that came in without an alpha channel and goes back out the
/// same way, Q312), bit depth 8, not interlaced, one zlib stream split across IDAT chunks, each chunk
/// CRC'd. Values are written as given — unpremultiplied, no gamma — which is how
/// <see cref="PngRows"/> hands them back, so a row read and written again is the
/// same bytes.
/// </para>
/// <para>
/// <b>Rows are filtered adaptively</b>: each row takes whichever of the five
/// filters gives the smallest sum of absolute byte values, the specification's
/// own suggested heuristic. A writer that always used no filter would round-trip
/// just as exactly and make every sheet it touched several times larger.
/// </para>
/// <para>
/// <b>Chunks</b> handed in are written between the header and the image data,
/// in order and unchanged — the caller copies a source file's colour chunks so
/// the rewritten file is shown the way the original was.
/// </para>
/// </remarks>
public sealed class PngRowWriter : IDisposable
{
    private const int IdatChunkBytes = 256 * 1024;

    private readonly Stream _target;
    private readonly IdatSink _sink;
    private readonly ZLibStream _deflate;
    private readonly int _stride;
    private readonly int _bpp;
    private byte[] _prior;
    private byte[] _current;
    private readonly byte[][] _candidates;
    private int _written;
    private bool _finished;

    public int Width { get; }
    public int Height { get; }

    /// <summary>True for colour type 6 (RGBA); false for 2 (RGB).</summary>
    public bool HasAlpha => _bpp == 4;

    /// <param name="target">Receives the file. Left open.</param>
    /// <param name="chunks">Ancillary chunks to place before the image data; IHDR, IDAT and IEND are refused.</param>
    /// <param name="alpha">
    /// False writes colour type 2. Rows are still handed in as RGBA, as
    /// <see cref="PngRows"/> gives them, and every alpha must be 255: a pixel
    /// that is not opaque cannot be written without an alpha channel, and is
    /// refused rather than silently made opaque.
    /// </param>
    public PngRowWriter(Stream target, int width, int height, IEnumerable<PngChunk>? chunks = null, bool alpha = true)
    {
        if (width is <= 0 or > PngHeader.MaxSide || height is <= 0 or > PngHeader.MaxSide)
            throw new ArgumentOutOfRangeException(nameof(width), $"{width}×{height} is not a usable PNG size.");
        _target = target;
        Width = width;
        Height = height;
        _bpp = alpha ? 4 : 3;
        _stride = width * _bpp;
        _prior = new byte[_stride];
        _current = new byte[_stride];
        _candidates = [.. Enumerable.Range(0, 5).Select(_ => new byte[1 + _stride])];

        target.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(ihdr, (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(ihdr[4..], (uint)height);
        ihdr[8] = 8;   // bit depth
        ihdr[9] = (byte)(alpha ? 6 : 2);   // truecolour, with or without alpha
        ihdr[10] = 0;  // deflate
        ihdr[11] = 0;  // adaptive filtering
        ihdr[12] = 0;  // not interlaced
        WriteChunk(target, "IHDR"u8, ihdr);

        foreach (var c in chunks ?? [])
        {
            if (c.Type.Length != 4 || c.Type is "IHDR" or "IDAT" or "IEND")
                throw new ArgumentException($"chunk '{c.Type}' cannot be copied", nameof(chunks));
            WriteChunk(target, System.Text.Encoding.ASCII.GetBytes(c.Type), c.Data);
        }

        _sink = new IdatSink(target);
        _deflate = new ZLibStream(_sink, CompressionLevel.Optimal, leaveOpen: true);
    }

    /// <summary>The next row, <see cref="Width"/> × 4 bytes of RGBA, whichever kind is written.</summary>
    /// <exception cref="ArgumentException">Too short, or, for an RGB image, a pixel that is not opaque.</exception>
    public void WriteRow(ReadOnlySpan<byte> rgba)
    {
        if (_finished || _written >= Height) throw new InvalidOperationException("every row has been written");
        if (rgba.Length < Width * 4) throw new ArgumentException("row too short", nameof(rgba));
        if (_bpp == 4) rgba[.._stride].CopyTo(_current);
        else
            for (int x = 0, s = 0, d = 0; x < Width; x++, s += 4, d += 3)
            {
                if (rgba[s + 3] != 255)
                    throw new ArgumentException($"pixel {x} of row {_written} has alpha {rgba[s + 3]}, and an RGB image has none", nameof(rgba));
                _current[d] = rgba[s];
                _current[d + 1] = rgba[s + 1];
                _current[d + 2] = rgba[s + 2];
            }
        _deflate.Write(Filter(_current, _written == 0 ? null : _prior));
        (_prior, _current) = (_current, _prior);
        _written++;
    }

    /// <summary>Closes the image data and writes IEND. Every row must have been written.</summary>
    public void Finish()
    {
        if (_finished) return;
        if (_written != Height) throw new InvalidOperationException($"{_written} of {Height} rows written");
        _deflate.Dispose();
        _sink.Flush();
        WriteChunk(_target, "IEND"u8, []);
        _finished = true;
    }

    public void Dispose()
    {
        _deflate.Dispose();
    }

    private ReadOnlySpan<byte> Filter(byte[] row, byte[]? prior)
    {
        var bpp = _bpp;
        var best = 0;
        var bestScore = long.MaxValue;
        for (var f = 0; f < 5; f++)
        {
            var o = _candidates[f];
            o[0] = (byte)f;
            long score = 0;
            for (var i = 0; i < row.Length; i++)
            {
                int a = i >= bpp ? row[i - bpp] : 0;
                int b = prior?[i] ?? 0;
                int c = i >= bpp && prior is not null ? prior[i - bpp] : 0;
                var v = f switch
                {
                    0 => row[i],
                    1 => (byte)(row[i] - a),
                    2 => (byte)(row[i] - b),
                    3 => (byte)(row[i] - ((a + b) >> 1)),
                    _ => (byte)(row[i] - Paeth(a, b, c)),
                };
                o[1 + i] = v;
                score += v < 128 ? v : 256 - v;
                if (score >= bestScore) break;
            }
            if (score < bestScore)
            {
                bestScore = score;
                best = f;
            }
        }
        return _candidates[best];
    }

    private static int Paeth(int a, int b, int c)
    {
        var p = a + b - c;
        int pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
        return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
    }

    private static void WriteChunk(Stream s, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> head = stackalloc byte[8];
        BinaryPrimitives.WriteUInt32BigEndian(head, (uint)data.Length);
        type.CopyTo(head[4..]);
        s.Write(head);
        s.Write(data);
        var crc = PngRows.Crc32.Update(PngRows.Crc32.Seed, type);
        crc = PngRows.Crc32.Update(crc, data);
        Span<byte> tail = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(tail, PngRows.Crc32.Finish(crc));
        s.Write(tail);
    }

    /// <summary>Gathers compressed bytes and writes them out as IDAT chunks.</summary>
    private sealed class IdatSink(Stream target) : Stream
    {
        private readonly byte[] _buffer = new byte[IdatChunkBytes];
        private int _used;

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> data)
        {
            while (data.Length > 0)
            {
                var n = Math.Min(data.Length, _buffer.Length - _used);
                data[..n].CopyTo(_buffer.AsSpan(_used));
                _used += n;
                data = data[n..];
                if (_used == _buffer.Length) Emit();
            }
        }

        public override void Flush()
        {
            if (_used > 0) Emit();
        }

        private void Emit()
        {
            WriteChunk(target, "IDAT"u8, _buffer.AsSpan(0, _used));
            _used = 0;
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
