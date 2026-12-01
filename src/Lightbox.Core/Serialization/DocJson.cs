using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;
using Lightbox.Core.Documents;

namespace Lightbox.Core.Serialization;

/// <summary>
/// Save/load of Lightbox documents. camelCase, enums as camelCase strings,
/// so the format reads naturally to humans and LLMs alike — and, on disk,
/// inside a gzip container, which keeps that formatting without paying for it
/// (Q65: 6.4× on a 400-stroke painting). <see cref="Load"/> sniffs the
/// container, so every plain-JSON document written before the change loads
/// unchanged, forever.
/// </summary>
public static class DocJson
{
    public static readonly JsonSerializerOptions Options = CreateOptions(indented: true);

    /// <summary>Compact variant for wire payloads (AI requests).</summary>
    public static readonly JsonSerializerOptions Compact = CreateOptions(indented: false);

    private static JsonSerializerOptions CreateOptions(bool indented)
    {
        var o = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            WriteIndented = indented,
        };
        o.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        o.Converters.Add(new FrameConverter());
        o.Converters.Add(new SymbolConverter());
        return o;
    }

    public static string Serialize(Doc doc) => JsonSerializer.Serialize(Stamped(doc), Options);

    /// <summary>
    /// The document with the version its content needs written on it. Every
    /// path that turns a document into bytes goes through here, so the number
    /// in the file is a fact about the file.
    /// </summary>
    /// <remarks>
    /// A document from a build newer than this one keeps the version it came
    /// with: this build cannot know what that content needs, and Q237's
    /// <c>savedByFormat</c> marker depends on the number staying put.
    /// </remarks>
    private static Doc Stamped(Doc doc)
    {
        if (!doc.IsFromANewerBuild) doc.Version = doc.RequiredVersion;
        return doc;
    }

    /// <remarks>
    /// Every way a document is read back ends in <see cref="HeldDrawings.Relink"/>:
    /// the file writes a held drawing once per cel, and the reader has to make
    /// it one drawing again (B467, Q260).
    /// </remarks>
    /// <summary>
    /// What every read ends in: holds joined back into one drawing (B467,
    /// Q260), and layer motion bounded (Q305) — a file can carry 1e400, which
    /// reads as Infinity and would make the next save throw.
    /// </summary>
    private static Doc Loaded(Doc doc) => LayerMotionOps.Sanitize(HeldDrawings.Relink(doc));

    public static Doc Deserialize(string json)
    {
        try
        {
            return Loaded(
                JsonSerializer.Deserialize<Doc>(json, Options)
                ?? throw new JsonException("Document deserialized to null."));
        }
        catch (JsonException e)
        {
            throw Explained(e, json.AsSpan(0, Math.Min(json.Length, VersionIsWithin)));
        }
    }

    /// <summary>How far into a document its version is looked for. It is written first.</summary>
    private const int VersionIsWithin = 256;

    /// <summary>
    /// A document that would not parse, with the reason an artist can act on
    /// when there is one: it was saved by a newer Lightbox (Q265).
    /// </summary>
    /// <remarks>
    /// A newer document that parses is opened and says so (Q234). One that does
    /// not — a stroke kind this build has no name for is the case that made
    /// this — failed with <i>"the JSON value could not be converted to
    /// ToolKind"</i>, because the version was only ever read off the finished
    /// document. Refused either way, so nothing was lost; this is what makes
    /// the refusal say why. Read from the head of the text rather than by
    /// parsing again: the parse is what just failed.
    /// </remarks>
    private static JsonException Explained(JsonException e, ReadOnlySpan<char> head)
    {
        const string key = "\"version\"";
        var at = head.IndexOf(key);
        if (at < 0) return e;
        var rest = head[(at + key.Length)..].TrimStart();
        if (rest.Length == 0 || rest[0] != ':') return e;
        rest = rest[1..].TrimStart();
        var digits = 0;
        while (digits < rest.Length && char.IsAsciiDigit(rest[digits])) digits++;
        if (!int.TryParse(rest[..digits], out var version) || version <= Doc.CurrentVersion) return e;
        return new JsonException(
            $"it was saved by a newer Lightbox (format {version}; this one reads up to format "
            + $"{Doc.CurrentVersion}) and holds something this version cannot read. Open it in the newer version.",
            e);
    }

    /// <summary>Write the document as gzip-compressed JSON, atomically.</summary>
    /// <remarks>
    /// <para>
    /// The container is gzip; the content is exactly what <see cref="Serialize"/>
    /// produces — indented, camelCase, readable the moment it is gunzipped. Q65
    /// measured the alternatives before choosing this: a 400-stroke painting is
    /// 9.8 MB as plain indented JSON and 1.5 MB gzipped, while every deeper
    /// saving on the list was either worth ~0.1% after compression
    /// (deduplicating brush blocks) or a determinism break (merging strokes).
    /// Compressing the container is the whole of the cheap win, so it is the
    /// only thing this does.
    /// </para>
    /// <para>
    /// <see cref="CompressionLevel.Fastest"/> rather than Optimal, because a
    /// save can happen on the UI thread when the artist presses Ctrl+S and
    /// Q60's constraint — saving must not stall — outranks the last slice of
    /// ratio. <c>DocJsonCompressionTests</c> prints the achieved sizes so the
    /// trade stays visible rather than asserted.
    /// </para>
    /// <para>
    /// Serialized straight into the stream rather than through
    /// <see cref="Serialize"/>: the indented string for a large painting is
    /// ~10 MB of UTF-16 that would exist only to be compressed and discarded.
    /// </para>
    /// <para>
    /// Atomic for the same reason <see cref="WriteAtomic"/> is: temp file, then
    /// move, so the file on disk is always the previous document or the
    /// complete new one.
    /// </para>
    /// </remarks>
    public static void Save(Doc doc, string path)
    {
        if (Path.GetDirectoryName(path) is { Length: > 0 } dir) Directory.CreateDirectory(dir);
        var temp = path + ".tmp";
        using (var file = File.Create(temp))
        using (var gzip = new GZipStream(file, CompressionLevel.Fastest))
        {
            JsonSerializer.Serialize(gzip, Stamped(doc), Options);
        }
        MoveIntoPlace(temp, path);
    }

    /// <summary>
    /// Write to a temporary file and move it into place.
    /// </summary>
    /// <remarks>
    /// A plain <c>WriteAllText</c> truncates the target before it writes, so a
    /// crash, a full disk or a killed process mid-save leaves a half-written
    /// document where the artist's work used to be. The move is atomic on every
    /// platform we ship to, so the file on disk is always either the previous
    /// version or the complete new one — never a prefix of it.
    ///
    /// Shared with <c>ProjectIo</c> rather than duplicated: a project writes
    /// many files per save, and the one that is not safe is the one that
    /// eventually eats a scene.
    /// </remarks>
    public static void WriteAtomic(string path, string text)
    {
        if (Path.GetDirectoryName(path) is { Length: > 0 } dir) Directory.CreateDirectory(dir);
        var temp = path + ".tmp";
        File.WriteAllText(temp, text);
        MoveIntoPlace(temp, path);
    }

    /// <summary>
    /// Move a finished temporary file over its destination, waiting out a brief
    /// hold on the destination (B416).
    /// </summary>
    /// <remarks>
    /// <para>
    /// On Windows the replacing move fails while anything holds the destination
    /// open without delete sharing — a virus scanner or the search indexer
    /// reading a file that was just written does exactly that, for a moment. It
    /// fails as a sharing violation or as access denied, for the same hold. Unretried, a
    /// save failed with "access denied" and the artist was told their work had
    /// not saved.
    /// </para>
    /// <para>
    /// <b>Short and bounded:</b> five more tries over about 1.5 s, then the
    /// failure goes to the caller as before. A file held for good is a real
    /// failure and must still say so; the destination is untouched either way,
    /// because a move either happens whole or not at all.
    /// </para>
    /// </remarks>
    public static void MoveIntoPlace(string temp, string path)
    {
        for (var wait = 50; ; wait *= 2)
        {
            try
            {
                File.Move(temp, path, overwrite: true);
                return;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && wait <= 800
                                      && File.Exists(temp))
            {
                Thread.Sleep(wait);
            }
        }
    }

    /// <summary>Read a document, gzipped or plain, by sniffing the container.</summary>
    /// <remarks>
    /// Every document written before the container was compressed is plain JSON
    /// and must load forever — the file's own first two bytes decide, not its
    /// extension and not its age, so both kinds keep the same
    /// <c>.lightbox.json</c> name and nothing that stores a path had to change.
    /// </remarks>
    public static Doc Load(string path)
    {
        using var file = File.OpenRead(path);
        return Load(file);
    }

    /// <summary>
    /// How far a document may inflate before the ratio below applies at all: no
    /// document under this size is ever refused (Q235). Settable so a test can
    /// make a bomb without allocating a gigabyte on the CI runner.
    /// </summary>
    public static long InflationFloorBytes = 256L << 20;

    /// <summary>
    /// How many times its size on disk a document may inflate past the floor.
    /// Real documents compress about 5× (the lab's 30-layer document: 25 MB on
    /// disk, 124 MB of JSON), and pixel-heavy ones about 1.3×, because their
    /// checkpoints are PNG; a gzip bomb compresses a thousandfold (Q235). 20×
    /// rather than 100× because the limit grows with the file: at 100× a 20 MB
    /// bomb was allowed 2 GB, past where the parser runs out of memory on one
    /// token (the sensitivity review). At 20× that file stops at 400 MB.
    /// </summary>
    public const int MaxInflationRatio = 20;

    /// <summary>
    /// A document from a stream that can seek — gzip, as <see cref="Save"/>
    /// writes it, or plain JSON, as older builds and hand edits do.
    /// </summary>
    public static Doc Load(Stream file)
    {
        var isGzip = file.ReadByte() == 0x1f && file.ReadByte() == 0x8b;
        file.Position = 0;
        if (isGzip)
        {
            using var gzip = new GZipStream(file, CompressionMode.Decompress, leaveOpen: true);
            // Q235: a document that would inflate far past its size on disk is
            // refused rather than read until memory runs out.
            var limit = Math.Max(InflationFloorBytes, file.Length * MaxInflationRatio);
            using var capped = new InflationCap(gzip, limit, file.Length);
            try
            {
                return Loaded(JsonSerializer.Deserialize<Doc>(capped, Options)
                    ?? throw new JsonException("Document deserialized to null."));
            }
            catch (JsonException e)
            {
                throw Explained(e, HeadOf(file));
            }
        }
        using var reader = new StreamReader(file, leaveOpen: true);
        return Deserialize(reader.ReadToEnd());
    }

    /// <summary>The first characters of a gzipped document, or nothing if they will not read.</summary>
    private static string HeadOf(Stream file)
    {
        try
        {
            file.Position = 0;
            using var gzip = new GZipStream(file, CompressionMode.Decompress, leaveOpen: true);
            var bytes = new byte[VersionIsWithin];
            var read = gzip.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
            return System.Text.Encoding.UTF8.GetString(bytes, 0, read);
        }
        catch (Exception inner) when (inner is IOException or InvalidDataException)
        {
            return "";
        }
    }

    /// <summary>
    /// A read-only stream that refuses to hand over more than its limit (Q235):
    /// the decompressed side of a document, counted as the parser reads it.
    /// </summary>
    private sealed class InflationCap(Stream inner, long limit, long onDisk) : Stream
    {
        private long _read;

        public override int Read(byte[] buffer, int offset, int count) => Count(inner.Read(buffer, offset, count));

        public override int Read(Span<byte> buffer) => Count(inner.Read(buffer));

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Count(await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false));

        private int Count(int read)
        {
            _read += read;
            if (_read > limit)
            {
                throw new InvalidDataException(
                    $"This document would expand past {limit >> 20} MB from {Math.Max(1, onDisk >> 20)} MB on disk, "
                    + "far more than any drawing this application writes, so it was not opened.");
            }
            return read;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _read; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>Deep clone via JSON round-trip.</summary>
    public static Doc Clone(Doc doc) => FromSnapshot(ToSnapshot(doc));

    /// <summary>
    /// Freeze a document into compact UTF-8 bytes — <see cref="Clone"/>'s write
    /// half.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Compact, and UTF-8 bytes rather than a string: the serializer writes
    /// UTF-8 natively, so asking for a <see cref="string"/> transcodes the whole
    /// document into UTF-16 on the way out and back again on the way in, for a
    /// buffer that only ever goes to a parser. Going through <see cref="Serialize"/>
    /// instead would also mean <c>WriteIndented</c> — 13.6 MB of pretty-printed
    /// UTF-16 on a 5 000-stroke painting, none of it ever read by a human.
    /// </para>
    /// <para>
    /// These briefly held undo snapshots (B142's first fix froze the document
    /// here and thawed it lazily on the first Ctrl+Z); the undo path now takes
    /// <see cref="Doc.Clone"/>, which is cheaper than this method alone. What
    /// remains behind this pair is <see cref="Clone"/> — the round trip for
    /// callers where a copy must also prove it survives serialization.
    /// </para>
    /// </remarks>
    public static byte[] ToSnapshot(Doc doc) => JsonSerializer.SerializeToUtf8Bytes(Stamped(doc), Compact);

    /// <summary>Rebuild a document from <see cref="ToSnapshot"/>'s bytes.</summary>
    public static Doc FromSnapshot(byte[] bytes) => Loaded(
        JsonSerializer.Deserialize<Doc>(bytes, Compact)
        ?? throw new JsonException("Document snapshot deserialized to null."));

    /// <summary>Deep clone of any part of a document, through the same converters.</summary>
    /// <remarks>
    /// The point of routing this through <see cref="Options"/> rather than
    /// hand-writing a copy per type: a <see cref="Layer"/> holds cels holding
    /// polymorphic frames, which only <see cref="FrameConverter"/> knows how to
    /// rebuild — and a field added to any of these is copied without anybody
    /// remembering to update a clone method.
    /// </remarks>
    public static T CloneValue<T>(T value) =>
        JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value, Options), Options)!;
}
