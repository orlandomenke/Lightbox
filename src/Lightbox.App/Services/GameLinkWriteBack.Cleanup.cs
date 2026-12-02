using System.Collections;
using System.Security.Cryptography;
using Lightbox.Core.Documents;
using Lightbox.Import.Unity;
using SkiaSharp;

namespace Lightbox.App.Services;

/// <summary>
/// What making one sheet's painted checkerboard really transparent would do,
/// worked out without writing anything (Q314). <see cref="Refused"/> says why it
/// cannot; otherwise the checker's colours and how many pixels go.
/// </summary>
public sealed class CheckerboardCleanup
{
    /// <summary>The texture, relative to the project.</summary>
    public required string Texture { get; init; }

    /// <summary>Why it cannot be cleaned, or null.</summary>
    public string? Refused { get; init; }

    /// <summary>The checker's two colours, when one was recognised.</summary>
    public SheetCheckerColours? Colours { get; init; }

    /// <summary>How many pixels become transparent.</summary>
    public long Keyed { get; init; }

    internal int Width { get; init; }
    internal int Height { get; init; }

    /// <summary>The game project it was worked out in.</summary>
    internal string? Root { get; init; }

    /// <summary>The pixels that become transparent, row-major.</summary>
    internal BitArray? Mask { get; init; }

    /// <summary>The file's bytes when this was worked out: anything since stops the cleanup.</summary>
    internal string? FileHash { get; init; }

    /// <summary>True for a pixel this cleanup makes transparent.</summary>
    internal bool KeyedAt(int x, int y) =>
        Mask is { } m && x >= 0 && y >= 0 && x < Width && y < Height && m[y * Width + x];
}

/// <summary>What a cleanup wrote.</summary>
/// <param name="Texture">The texture, relative to the project.</param>
/// <param name="Backup">Where the original was copied; null with no backup folder.</param>
/// <param name="Keyed">How many pixels became transparent.</param>
public sealed record CheckerboardCleanupResult(string Texture, string? Backup, long Keyed);

/// <remarks>
/// <para>
/// <b>Making a painted checkerboard really transparent (Q314).</b> Write-back
/// refuses a sheet with no real transparency whose edge is not one colour
/// (<see cref="MixedBackgroundException"/>), and most such sheets are a
/// checkerboard an image editor saved as colour. This turns it into real
/// transparency once, so the sheet becomes ordinary art the link writes to as
/// it writes to any other.
/// </para>
/// <para>
/// <b>Only checker joined to the edge goes.</b> <see cref="SheetChecker"/>
/// learns the two colours from the edge; a pixel is keyed when its colour lies
/// on the line between them and it is joined, through other such pixels, to the
/// sheet's edge. A white highlight enclosed by a figure stays. Edge pixels that
/// were smoothed against the checker keep a faint fringe.
/// </para>
/// <para>
/// <b>Its own step, and its own proof.</b> It is the one change the link makes
/// outside the cells being drawn, so it is never part of a write-back: the
/// artist sees the sheet as it would be first. The staged file is decoded beside
/// the original, and every pixel must be byte-identical, or have been checker
/// and now be fully transparent. Then, as for a write-back, the original is
/// copied out of the project and a rename replaces it; the <c>.meta</c> and
/// <c>.anim</c> are never written, and an RGB file comes out RGBA, the one way
/// it can hold transparency.
/// </para>
/// <para>
/// <b>The record follows.</b> The cleanup changes pixels inside the clip's cells
/// (the checker round each figure), so each cell's recorded hash that matched
/// the file before is moved to what was written: the next write-back is checked
/// against the cleaned sheet, not called stale by it. Other clips on the sheet
/// see their cells as changed, which is true, and reopen.
/// </para>
/// </remarks>
public static partial class GameLinkWriteBack
{
    /// <summary>
    /// Works out making <paramref name="texture"/>'s painted checkerboard really
    /// transparent, writing nothing.
    /// </summary>
    /// <param name="texture">A texture the document's clip shows, relative to the project.</param>
    public static CheckerboardCleanup PlanCleanup(Doc doc, UnityProjectIndex index, string texture, GameWriteBackOptions? options = null)
    {
        options ??= new GameWriteBackOptions();
        CheckerboardCleanup Refuse(string why) => new() { Texture = texture, Refused = why };

        if (doc.GameSource is not { } source) return Refuse("this document was not opened from a game clip");
        if (!source.Tracks.SelectMany(t => t.Frames).Any(f => string.Equals(f.TexturePath, texture, StringComparison.OrdinalIgnoreCase)))
            return Refuse($"the clip does not show {texture}");
        try
        {
            var full = FullPath(index.Root, texture);
            var hash = FileHash(full);
            using var stream = File.OpenRead(full);
            using var rows = PngRows.Open(stream, texture);
            if ((long)rows.Width * rows.Height * 4 > options.MaxDecodedBytes || (long)rows.Width * rows.Height > int.MaxValue)
                return Refuse($"cleaning it means decoding more than the {options.MaxDecodedBytes:N0} bytes allowed");
            var (colours, problem) = Learn(rows, texture);
            if (colours is null) return Refuse(problem!);

            using var again = File.OpenRead(full);
            using var second = PngRows.Open(again, texture);
            if (second.Width != rows.Width || second.Height != rows.Height)
                return Refuse($"{texture} changed while it was being read; try again");
            var mask = Mask(second, colours, out var keyed);
            if (keyed == 0) return Refuse($"no pixel of {texture}'s checkerboard is joined to its edge");
            return new CheckerboardCleanup
            {
                Texture = texture,
                Colours = colours,
                Keyed = keyed,
                Width = rows.Width,
                Height = rows.Height,
                Mask = mask,
                FileHash = hash,
                Root = index.Root,
            };
        }
        catch (Exception e) when (e is FormatException or IOException or UnauthorizedAccessException or GameWriteBackException or ArgumentException)
        {
            return Refuse($"{texture} cannot be cleaned: {e.Message}");
        }
    }

    /// <summary>
    /// Makes the checkerboard a plan found really transparent, and moves the
    /// document's record to the cleaned sheet.
    /// </summary>
    /// <exception cref="GameWriteBackException">It stopped; the game project was not changed.</exception>
    public static CheckerboardCleanupResult Clean(Doc doc, CheckerboardCleanup plan, GameWriteBackOptions? options = null)
    {
        options ??= new GameWriteBackOptions();
        if (plan.Refused is not null || plan.Mask is null || plan.Colours is null)
            throw new GameWriteBackException(plan.Refused ?? "there is no checkerboard to clean");
        if (doc.GameSource is not { } source) throw new GameWriteBackException("this document was not opened from a game clip");
        var root = RootOf(plan);
        var label = plan.Texture;
        string full, temp;
        try
        {
            full = FullPath(root, label);
            temp = Path.Combine(Path.GetDirectoryName(full)!, "." + Path.GetFileName(full) + ".lightbox-clean");
        }
        catch (Exception e) when (e is IOException or ArgumentException)
        {
            throw new GameWriteBackException($"the cleanup stopped: {e.Message}", e);
        }

        // The clip's cells on this sheet whose record matches the file: their
        // hashes follow the cleanup.
        var cells = source.Tracks.SelectMany(t => t.Frames)
            .Where(f => string.Equals(f.TexturePath, label, StringComparison.OrdinalIgnoreCase) && f.Cell is { Length: 4 } && f.SourceHash is not null)
            .GroupBy(f => f.Sprite).Select(g => (g.Key, Rect: SKRectI.Create(g.First().Cell![0], g.First().Cell![1], g.First().Cell![2], g.First().Cell![3])))
            .Where(c => c.Rect.Left >= 0 && c.Rect.Top >= 0 && c.Rect.Right <= plan.Width && c.Rect.Bottom <= plan.Height)
            .ToList();
        try
        {
            // The stamp first: a change after it is caught at the rename, one
            // before it by the hash.
            var stamp = Stamp(full);
            if (FileHash(full) != plan.FileHash)
                throw new GameWriteBackException($"{label} has changed since the preview; nothing was written");
            ClearTemp(temp, label);
            Func<int, int, bool> keyed = options.KeyAlso is { } also ? (x, y) => plan.KeyedAt(x, y) || also(x, y) : plan.KeyedAt;
            StageClean(full, temp, label, plan, keyed);
            var (before, after) = ProveClean(full, temp, label, plan, cells);

            string? backup = null;
            if (options.BackupDirectory is { } dir)
            {
                var folder = Path.Combine(dir, DateTime.Now.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture)
                    + "-" + System.Guid.NewGuid().ToString("N")[..8]);
                backup = Path.Combine(folder, label.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                File.Copy(full, backup, overwrite: false);
            }
            if (Stamp(full) != stamp)
                throw new GameWriteBackException($"{label} changed while it was being rewritten; nothing was written");
            File.Move(temp, full, overwrite: true);

            foreach (var f in source.Tracks.SelectMany(t => t.Frames))
                if (string.Equals(f.TexturePath, label, StringComparison.OrdinalIgnoreCase)
                    && before.TryGetValue(f.Sprite, out var old) && f.SourceHash == old)
                    f.SourceHash = after[f.Sprite];
            return new CheckerboardCleanupResult(label, backup, plan.Keyed);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException or ArgumentException)
        {
            throw new GameWriteBackException($"the cleanup stopped: {e.Message}", e);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    // ---- helpers ---------------------------------------------------------------------

    /// <summary>The project a cleanup plan was made in.</summary>
    private static string RootOf(CheckerboardCleanup plan) =>
        plan.Root ?? throw new GameWriteBackException("the cleanup does not know its game project");

    private static string FileHash(string full)
    {
        using var s = File.OpenRead(full);
        return Convert.ToHexStringLower(SHA256.HashData(s));
    }

    /// <summary>The checker on the sheet's edge, or why there is none to clean.</summary>
    private static (SheetCheckerColours? Colours, string? Problem) Learn(PngRows rows, string label)
    {
        int w = rows.Width, h = rows.Height;
        var top = new Rgb[w];
        var bottom = new Rgb[w];
        var left = new Rgb[h];
        var right = new Rgb[h];
        var row = new byte[w * 4];
        var translucent = false;
        for (var y = 0; y < h; y++)
        {
            rows.ReadRow(row);
            if (rows.HasAlpha && !translucent)
                for (var i = 3; i < row.Length; i += 4)
                    if (row[i] != 255) { translucent = true; break; }
            if (y == 0) for (var x = 0; x < w; x++) top[x] = At(row, x);
            if (y == h - 1) for (var x = 0; x < w; x++) bottom[x] = At(row, x);
            left[y] = At(row, 0);
            right[y] = At(row, w - 1);
        }
        rows.VerifyChunk();
        if (translucent) return (null, $"{label} already has transparency; there is nothing to clean");
        var colours = SheetChecker.Recognise([top, bottom, left, right]);
        return colours is null
            ? (null, $"{label}'s edge is not a checkerboard Lightbox recognises, two colours alternating all round it, so nothing would be cleaned")
            : (colours, null);
    }

    private static Rgb At(byte[] row, int x) => new(row[x * 4], row[x * 4 + 1], row[x * 4 + 2]);

    /// <summary>Checker pixels joined to the sheet's edge through other checker pixels.</summary>
    private static BitArray Mask(PngRows rows, SheetCheckerColours colours, out long keyed)
    {
        int w = rows.Width, h = rows.Height;
        var checker = new BitArray(w * h);
        var row = new byte[w * 4];
        for (var y = 0; y < h; y++)
        {
            rows.ReadRow(row);
            for (var x = 0; x < w; x++)
                if (row[x * 4 + 3] == 255 && colours.Matches(row[x * 4], row[x * 4 + 1], row[x * 4 + 2]))
                    checker[y * w + x] = true;
        }
        rows.VerifyChunk();

        return Flood(checker, w, h, out keyed);
    }

    /// <summary>
    /// The pixels of <paramref name="open"/> joined to the sheet's edge through
    /// other open pixels (4-way, scanline). The stack is bounded: a sheet built
    /// to make it grow past what any real background needs is refused rather
    /// than allowed to take the memory.
    /// </summary>
    internal static BitArray Flood(BitArray open, int w, int h, out long reached)
    {
        var mask = new BitArray(w * h);
        var stack = new Stack<(int X, int Y)>();
        var limit = (long)w * h / 4 + 4L * (w + h) + 64;
        bool Open(int x, int y) => open[y * w + x] && !mask[y * w + x];
        for (var x = 0; x < w; x++) { stack.Push((x, 0)); stack.Push((x, h - 1)); }
        for (var y = 0; y < h; y++) { stack.Push((0, y)); stack.Push((w - 1, y)); }
        reached = 0;
        while (stack.Count > 0)
        {
            var (sx, sy) = stack.Pop();
            if (!Open(sx, sy)) continue;
            int l = sx, r = sx;
            while (l > 0 && Open(l - 1, sy)) l--;
            while (r < w - 1 && Open(r + 1, sy)) r++;
            for (var x = l; x <= r; x++) mask[sy * w + x] = true;
            reached += r - l + 1;
            foreach (var ny in (ReadOnlySpan<int>)[sy - 1, sy + 1])
            {
                if (ny < 0 || ny >= h) continue;
                var inRun = false;
                for (var x = l; x <= r; x++)
                {
                    var o = Open(x, ny);
                    if (o && !inRun) stack.Push((x, ny));
                    inRun = o;
                }
            }
            if (stack.Count > limit)
                throw new GameWriteBackException("the sheet's background is too tangled to trace; nothing was written");
        }
        return mask;
    }

    /// <summary>Streams the sheet into <paramref name="temp"/> as RGBA, each keyed pixel fully transparent.</summary>
    private static void StageClean(string full, string temp, string label, CheckerboardCleanup plan, Func<int, int, bool> keyed)
    {
        using var input = File.OpenRead(full);
        using var rows = PngRows.Open(input, label, keepChunks: true);
        if (rows.Width != plan.Width || rows.Height != plan.Height)
            throw new GameWriteBackException($"{label} has changed since the preview; nothing was written");
        using var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16);
        // sBIT describes the colour type it was written for; the file is RGBA now.
        using (var writer = new PngRowWriter(output, rows.Width, rows.Height,
                   rows.Chunks.Where(c => CopiesAcrossARewrite(c) && c.Type != "sBIT"), alpha: true))
        {
            var row = new byte[rows.Width * 4];
            for (var y = 0; y < rows.Height; y++)
            {
                rows.ReadRow(row);
                for (var x = 0; x < rows.Width; x++)
                    if (keyed(x, y)) row.AsSpan(x * 4, 4).Clear();
                writer.WriteRow(row);
            }
            rows.VerifyChunk();
            writer.Finish();
        }
        output.Flush(flushToDisk: true);
    }

    /// <summary>
    /// Decodes the staged file beside the original: every pixel byte-identical,
    /// or checker before and fully transparent now. Returns each recorded
    /// cell's hash before and after.
    /// </summary>
    private static (Dictionary<long, string> Before, Dictionary<long, string> After) ProveClean(string full, string temp, string label,
        CheckerboardCleanup plan, List<(long Sprite, SKRectI Rect)> cells)
    {
        var shaBefore = cells.ToDictionary(c => c.Sprite, _ => IncrementalHash.CreateHash(HashAlgorithmName.SHA256));
        var shaAfter = cells.ToDictionary(c => c.Sprite, _ => IncrementalHash.CreateHash(HashAlgorithmName.SHA256));
        try
        {
            using var a = File.OpenRead(full);
            using var b = File.OpenRead(temp);
            using var before = PngRows.Open(a, label);
            using var after = PngRows.Open(b, label + " (cleaned)");
            if (before.Width != after.Width || before.Height != after.Height || !after.HasAlpha)
                throw new GameWriteBackException($"{label}: the cleaned texture is not the same size, or has no alpha; nothing was written");
            var w = before.Width;
            var rowA = new byte[w * 4];
            var rowB = new byte[w * 4];
            var clearedAt = new BitArray(w * before.Height);
            long cleared = 0;
            for (var y = 0; y < before.Height; y++)
            {
                before.ReadRow(rowA);
                after.ReadRow(rowB);
                for (var x = 0; x < w; x++)
                {
                    var p = x * 4;
                    if (rowA.AsSpan(p, 4).SequenceEqual(rowB.AsSpan(p, 4))) continue;
                    var nowClear = rowB.AsSpan(p, 4).IndexOfAnyExcept((byte)0) < 0;
                    if (!nowClear || rowA[p + 3] != 255 || !plan.Colours!.Matches(rowA[p], rowA[p + 1], rowA[p + 2]))
                        throw new GameWriteBackException($"{label}: the cleanup changed pixel ({x}, {y}), which was not checkerboard; nothing was written");
                    clearedAt[y * w + x] = true;
                    cleared++;
                }
                foreach (var c in cells)
                    if (y >= c.Rect.Top && y < c.Rect.Bottom)
                    {
                        shaBefore[c.Sprite].AppendData(rowA, c.Rect.Left * 4, c.Rect.Width * 4);
                        shaAfter[c.Sprite].AppendData(rowB, c.Rect.Left * 4, c.Rect.Width * 4);
                    }
            }
            before.VerifyChunk();
            after.VerifyChunk();
            // A keyed pixel that was transparent already cannot occur (the sheet
            // had none), so every keyed pixel is a changed one.
            // And every cleared pixel is joined to the edge through cleared
            // pixels: worked out again from the files, not taken from the plan's
            // mask, so a fault in the planning flood cannot clear an enclosed
            // highlight unseen.
            Flood(clearedAt, w, before.Height, out var joined);
            if (joined != cleared)
                throw new GameWriteBackException($"{label}: the cleanup cleared {cleared - joined:N0} pixels not joined to the sheet's edge; nothing was written");
            if (cleared != plan.Keyed)
                throw new GameWriteBackException($"{label}: the cleanup cleared {cleared:N0} pixels where the preview showed {plan.Keyed:N0}; nothing was written");
            return (shaBefore.ToDictionary(kv => kv.Key, kv => Convert.ToHexStringLower(kv.Value.GetHashAndReset())),
                shaAfter.ToDictionary(kv => kv.Key, kv => Convert.ToHexStringLower(kv.Value.GetHashAndReset())));
        }
        finally
        {
            foreach (var h in shaBefore.Values.Concat(shaAfter.Values)) h.Dispose();
        }
    }
}
