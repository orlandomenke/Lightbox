using System.Security.Cryptography;
using System.Text;
using Lightbox.Core.Documents;
using Lightbox.Import.Unity;
using Lightbox.Raster;
using SkiaSharp;

namespace Lightbox.App.Services;

/// <summary>
/// A grown sheet's planned write (Q315): the sheet and its <c>.meta</c> as
/// they were at the preview, the <c>.meta</c> to write, and where the texture grows.
/// </summary>
/// <param name="Texture">The sheet, relative to the game, as the guid map names it now.</param>
/// <param name="PngHash">The sheet's bytes at the preview; the write stops if they changed.</param>
/// <param name="MetaHash">The <c>.meta</c>'s bytes at the preview, likewise — a sprite added in Unity would take a cell.</param>
/// <param name="Meta">The <c>.meta</c> to write; null when nothing is added, and it is not touched.</param>
/// <param name="Old">Every sprite the sheet had at the preview, which the written <c>.meta</c> must keep exactly.</param>
internal sealed record GameSheetGrowth(
    string Texture,
    string Guid,
    string PngHash,
    string MetaHash,
    string? Meta,
    UnityGridGrowth Growth,
    IReadOnlyList<UnitySpriteSlice> Old);

/// <remarks>
/// <para>
/// <b>Growing a sheet that starts empty (Q315, Q318, Q319).</b> Only a document
/// made by <i>New game clip</i> has a grid (<see cref="GameSource.Grid"/>). On
/// one, a drawing with ink and no sprite — no record, or the record of a blank
/// key — becomes a new sprite in the lowest free cell; the <c>.meta</c> gains
/// it through <see cref="UnityTextureMetaWriter"/>, and the clip a key per
/// exposure through <see cref="UnityAnimWriter"/>, by the same three-way timing
/// plan as any clip.
/// </para>
/// <para>
/// <b>Nothing existing moves.</b> The sheet grows right, then up
/// (<see cref="UnityGridSheet"/>), so every old rect is the same in Unity's
/// numbers and every old row lands <see cref="UnityGridGrowth.AddedTop"/> rows
/// lower in the PNG. The write proves both: the staged PNG decodes to every old
/// pixel moved by exactly that much, and the staged <c>.meta</c> reads back with
/// every old sprite's name, id, rect and pivot.
/// </para>
/// <para>
/// <b>Renames run PNG, <c>.meta</c>, clip.</b> After the PNG alone the old
/// rects still describe the old sprites in the taller texture; after the
/// <c>.meta</c> the new sprites exist but no key uses them. Each prefix leaves
/// the game whole, and the record follows each file as it lands.
/// </para>
/// </remarks>
public static partial class GameLinkWriteBack
{
    /// <summary>
    /// A grid document's sprites and timing: which drawings are new, where they
    /// go, the cells to write for them, and the clip's keys.
    /// </summary>
    /// <returns>A refusal for the whole plan, or the timing, the clip edit, the growth and the new cells.</returns>
    private static (string? Refused, GameTimingChange Timing, GameClipEdit? Edit, GameSheetGrowth? Growth, List<GameWriteBackCell> Added)
        PlanGrowth(Doc doc, GameSource source, GameSourceGrid grid, GameSourceTrack drawn, Layer layer, UnityProjectIndex index,
            List<string> notes, FrameBitmapCache cache, HashSet<string> skip)
    {
        var none = (GameTimingChange.None, (GameClipEdit?)null, (GameSheetGrowth?)null, new List<GameWriteBackCell>());
        (string?, GameTimingChange, GameClipEdit?, GameSheetGrowth?, List<GameWriteBackCell>) Refuse(string why) =>
            (why, none.Item1, null, null, []);

        // The record is the document's, so a hostile one is refused before anything is read.
        // (Read through a nullable: a document's JSON can put null where the model has a default.)
        var pivot = (double[]?)grid.Pivot;
        var gridTexture = (string?)grid.Texture;
        if (grid.CellWidth != doc.Scene.Width || grid.CellHeight != doc.Scene.Height || grid.Columns < 1
            || grid.Columns > UnityGridSheet.RowWidth || pivot is not { Length: 2 }
            || !pivot.All(p => double.IsFinite(p) && p is >= 0 and <= 1)
            || gridTexture is null || !System.Text.RegularExpressions.Regex.IsMatch(gridTexture, "^[0-9a-fA-F]{32}$")
            || string.IsNullOrEmpty((string?)grid.TexturePath))
            return Refuse("the document's grid does not match its canvas; its link record is damaged");
        // Only the clip's own sheet grows (Q318): every sprite the record and the
        // clip show is on it, so a record naming another sheet's guid grows nothing.
        if (source.Tracks.SelectMany(t => t.Frames).Any(f => f.Texture is not null && !string.Equals(f.Texture, grid.Texture, StringComparison.OrdinalIgnoreCase)))
            return Refuse("the clip shows sprites from another sheet too, so its sheet is not one New game clip made; nothing grows");
        try
        {
            var (_, clipText) = ReadClip(index, source.Clip);
            var keys = UnityAnimReader.Read(clipText, source.Clip).Tracks.SelectMany(t => t.Keys);
            if (keys.Any(k => k.Sprite is { } r && !string.Equals(r.Guid, grid.Texture, StringComparison.OrdinalIgnoreCase)))
                return Refuse("the clip in the game shows sprites from another sheet, so its sheet is not one New game clip made; nothing grows");
        }
        catch (Exception e) when (e is FormatException or IOException or UnauthorizedAccessException or GameWriteBackException)
        {
            return Refuse($"the clip cannot be read: {e.Message}");
        }
        UnityGridSheet layout;
        try
        {
            layout = UnityGridSheet.For(grid.CellWidth, grid.CellHeight) with { Columns = grid.Columns };
        }
        catch (ArgumentException)
        {
            return Refuse("the document's grid is not one a sheet can have; its link record is damaged");
        }

        // ---- the sheet as the game holds it now ---------------------------------------
        var guid = gridTexture.ToLowerInvariant();
        if (index.AssetPath(guid) is not { } texture)
            return Refuse($"the clip's sheet ({grid.TexturePath}) is no longer in the game");
        string pngHash, metaHash, metaText;
        int width, height;
        UnityTextureMeta meta;
        try
        {
            var full = FullPath(index.Root, texture);
            var metaPath = full + ".meta";
            NoLinks(index.Root, metaPath, texture + ".meta");
            pngHash = FileHash(full);
            metaHash = FileHash(metaPath);
            using (var s = File.OpenRead(full)) (width, height) = PngHeader.ReadSize(s, texture);
            metaText = UnityProjectScanner.ReadBounded(metaPath, index.MaxFileBytes, texture + ".meta");
            meta = UnityTextureMetaReader.Read(metaText, texture + ".meta", Path.GetFileNameWithoutExtension(texture), width, height);
        }
        catch (Exception e) when (e is FormatException or IOException or UnauthorizedAccessException or GameWriteBackException)
        {
            return Refuse($"the clip's sheet cannot be read: {e.Message}");
        }
        if (meta.Guid != guid) return Refuse($"{texture}.meta names another texture now");
        // Only a sheet New game clip made carries the marker (Q318): a document
        // naming any other sheet's guid, a grid-sliced one included, grows nothing.
        if (UnityYaml.Parse(metaText, texture + ".meta").FirstOrDefault()?.Root["TextureImporter"]?["userData"]?.Text?.Trim() != UnityNewClip.SheetMarker)
            return Refuse($"{texture} was not made by New game clip, so it does not grow; only its existing sprites can be redrawn");
        if (meta.SpriteMode != UnityTextureMeta.ModeMultiple)
            return Refuse($"{texture} is no longer a sheet of several sprites, so it cannot grow");
        if (meta.Problems.Count > 0)
            return Refuse($"{texture} has a sprite this build cannot read ({meta.Problems[0]}), so it cannot be shown that growing leaves it alone");

        // ---- which drawings are new --------------------------------------------------
        var shown = ShownOn(layer, doc.Scene.FrameCount, drawn);
        var place = SKRectI.Create(0, 0, grid.CellWidth, grid.CellHeight);
        var fresh = new List<(Frame Drawing, List<int> Starts, byte[] Pixels)>();
        var blank = new HashSet<string>(StringComparer.Ordinal);
        foreach (var s in shown)
        {
            if (s.Record is { Texture: not null }) continue;
            if (fresh.FindIndex(f => f.Drawing.Id == s.Drawing.Id) is var at and >= 0) { fresh[at].Starts.Add(s.Start); continue; }
            if (blank.Contains(s.Drawing.Id)) continue;
            // A drawing that renders to nothing is a blank key, not a sprite.
            var px = Blank(s.Drawing) ? null : Cut(doc.Scene, cache, s.Start, skip, place).Pixels;
            if (px is null || px.AsSpan().IndexOfAnyExcept((byte)0) < 0) blank.Add(s.Drawing.Id);
            else fresh.Add((s.Drawing, [s.Start], px));
        }

        // ---- where they go, and the .meta that names them ------------------------------
        UnityGridGrowth growth;
        try
        {
            growth = layout.Grow(width, height, meta.Slices.Select(s => (s.UnityX, s.UnityY, s.Width, s.Height)).ToList(), fresh.Count);
        }
        catch (FormatException e)
        {
            return Refuse($"{texture} cannot grow: {e.Message}");
        }
        var assetName = Path.GetFileNameWithoutExtension(texture);
        var ids = new Dictionary<string, (long Id, string Name)>(StringComparer.Ordinal);
        string? newMeta = null;
        if ((fresh.Count > 0 || growth.Width != growth.OldWidth || growth.Height != growth.OldHeight)
            && ImporterProblem(metaText, texture, growth) is { } settings) return Refuse(settings);
        if (fresh.Count > 0)
        {
            var rects = meta.Slices.Select(s => new UnitySpriteRect(s.Name, s.UnityX, s.UnityY, s.Width, s.Height, s.PivotX, s.PivotY)).ToList();
            rects.AddRange(growth.Cells.Select(i => new UnitySpriteRect($"{assetName}_{i}", layout.Cell(i).X, layout.Cell(i).Y,
                layout.CellWidth, layout.CellHeight, pivot[0], pivot[1])));
            try
            {
                // Every sprite it has is copied whole: borders, outlines, physics
                // shapes and rigs set in Unity are never reset by growing.
                var written = UnityTextureMetaWriter.WithSprites(metaText, texture + ".meta", assetName, rects, keepUnmoved: true);
                if (written.Kept.Count != meta.Slices.Count || written.Removed.Count > 0 || written.Added.Count != fresh.Count || written.Loses.Count > 0)
                    return Refuse($"growing {texture} would change a sprite it has ({string.Join(", ", written.Removed.Concat(written.Loses).DefaultIfEmpty("its identity"))}); nothing is written");
                var back = ProveGrownMeta(written.Text, metaText, texture, growth, meta.Slices, rects.Skip(meta.Slices.Count).ToList(), written);
                for (var k = 0; k < fresh.Count; k++) ids[fresh[k].Drawing.Id] = back[k];
                newMeta = written.Text;
            }
            catch (FormatException e)
            {
                return Refuse($"{texture} cannot grow: {e.Message}");
            }
        }

        // ---- the new cells --------------------------------------------------------------
        var added = new List<GameWriteBackCell>();
        for (var k = 0; k < fresh.Count; k++)
        {
            var (x, top) = growth.TopLeft(growth.Cells[k]);
            var (id, name) = ids[fresh[k].Drawing.Id];
            added.Add(new GameWriteBackCell(name, id, texture, SKRectI.Create(x, top, layout.CellWidth, layout.CellHeight),
                fresh[k].Starts, GameWriteBackStatus.Ready, "a new sprite: the sheet has no cell for this drawing yet", [],
                fresh[k].Pixels, default, Drawn: fresh[k].Pixels, Pivot: [pivot[0], pivot[1]], Added: true, DrawingId: fresh[k].Drawing.Id));
        }
        if (growth.AddedTop > 0 || growth.Width > growth.OldWidth)
            notes.Add($"{texture} grows from {growth.OldWidth}×{growth.OldHeight} to {growth.Width}×{growth.Height}; no existing sprite moves");

        // ---- the clip's keys: every exposure, blank ones included ----------------------
        var names = new Dictionary<UnitySpriteRef, string>();
        foreach (var f in drawn.Frames)
            if (RefOf(f) is { } r && f.Name is { } n) names.TryAdd(r, n);
        foreach (var (id, name) in ids.Values) names.TryAdd(new UnitySpriteRef(guid, id), name);
        string Name(UnitySpriteRef? r) => r is not { } s ? "a blank key" : names.GetValueOrDefault(s) ?? $"sprite {s.FileId}";

        // A sprite whose .meta landed and whose keys did not is in the sheet, not in the clip's timing.
        var baseline = drawn.Frames.Where(f => f.Unkeyed != true).OrderBy(f => f.Start).Select(f => new UnityExposure(f.Start, f.Length, RefOf(f))).ToList();
        var ours = shown.Select(s => new UnityExposure(s.Start, s.Length,
            ids.TryGetValue(s.Drawing.Id, out var n) ? new UnitySpriteRef(guid, n.Id)
            : s.Record is { Texture: not null } rec ? RefOf(rec) : null)).ToList();
        if (ours.Count == 0) return Refuse("the drawing layer is empty, so the clip would have no keys");
        var (timing, edit) = ClipTiming(source, drawn, baseline, ours, shown.Select(s => (s.Drawing.Id, s.Start, s.Length)).ToList(),
            index, notes, Name);
        // New sprites no key uses would be orphans the moment they land.
        if (fresh.Count > 0 && edit is null)
            return Refuse(timing.Reason is { } why
                ? $"the new frames need the clip's keys, and the clip cannot take them: {why}"
                : "the new frames need the clip's keys, and the clip has nothing to write");
        return (null, timing, edit, new GameSheetGrowth(texture, guid, pngHash, metaHash, newMeta, growth, meta.Slices), added);
    }

    /// <summary>
    /// Reads the grown <c>.meta</c> back as Unity's importer would see it at the
    /// grown size: every old sprite exactly as it was, every new one at its
    /// cell. Returns the new sprites' ids and names, in order.
    /// </summary>
    private static List<(long Id, string Name)> ProveGrownMeta(string text, string oldText, string texture, UnityGridGrowth growth,
        IReadOnlyList<UnitySpriteSlice> old, IReadOnlyList<UnitySpriteRect> fresh, UnityMetaSpriteWrite written)
    {
        // Every old sprite's entry, every line of it, exactly as it was.
        var before = UnityTextureMetaWriter.SpriteItems(oldText);
        var after = UnityTextureMetaWriter.SpriteItems(text);
        foreach (var o in old)
            if (!before.TryGetValue(o.Name, out var was) || !after.TryGetValue(o.Name, out var now) || was != now)
                throw new FormatException($"the grown {texture}.meta would not carry {o.Name} through unchanged");
        var back = UnityTextureMetaReader.Read(text, texture + ".meta", Path.GetFileNameWithoutExtension(texture), growth.Width, growth.Height);
        if (back.Problems.Count > 0 || back.Slices.Count != old.Count + fresh.Count)
            throw new FormatException($"the grown {texture}.meta would not read back as {old.Count + fresh.Count} sprites");
        foreach (var o in old)
        {
            var b = back.Slices.FirstOrDefault(s => s.Name == o.Name);
            if (b is null || b.InternalId != o.InternalId || b.UnityX != o.UnityX || b.UnityY != o.UnityY
                || b.Width != o.Width || b.Height != o.Height || b.PivotX != o.PivotX || b.PivotY != o.PivotY)
                throw new FormatException($"the grown {texture}.meta would not keep {o.Name} as it is");
        }
        var result = new List<(long, string)>();
        var addedNames = written.Sprites.Skip(old.Count).Select(s => s.Name).ToList();
        for (var k = 0; k < fresh.Count; k++)
        {
            var b = back.Slices.Single(s => s.Name == addedNames[k]);
            if (b.UnityX != fresh[k].X || b.UnityY != fresh[k].Y || b.Width != fresh[k].Width || b.Height != fresh[k].Height
                || old.Any(o => o.InternalId == b.InternalId))
                throw new FormatException($"the grown {texture}.meta would not place {b.Name} in its cell");
            result.Add((b.InternalId, b.Name));
        }
        return result;
    }

    /// <summary>
    /// Why Unity would not import the grown sheet as grown, or null: a power-of-two
    /// rescale moves every rect, and a maximum size below the grown sheet
    /// downscales the whole of it. Both are settings an artist can change in Unity.
    /// </summary>
    private static string? ImporterProblem(string metaText, string texture, UnityGridGrowth growth)
    {
        var importer = UnityYaml.Parse(metaText, texture + ".meta").FirstOrDefault()?.Root["TextureImporter"];
        if (importer is null) return $"{texture}.meta is not a texture's";
        if (importer["nPOTScale"] is { } npot && npot.TryLong(out var n) && n != 0)
            return $"{texture} is set to be rescaled to a power of two in Unity, which would move every sprite as it grows; set Non-Power of 2 to None";
        var side = Math.Max(growth.Width, growth.Height);
        long Max(UnityYamlNode? node) => node is not null && node.TryLong(out var v) ? v : long.MaxValue;
        var limits = new List<(string Where, long Max)>();
        foreach (var p in importer["platformSettings"]?.Items ?? [])
        {
            var target = p["buildTarget"]?.Text ?? "";
            var overridden = p["overridden"] is { } o && o.TryLong(out var ov) && ov != 0;
            if (target == "DefaultTexturePlatform" || overridden) limits.Add((target == "DefaultTexturePlatform" ? "Max Size" : $"{target}'s Max Size", Max(p["maxTextureSize"])));
        }
        if (limits.Count == 0) limits.Add(("Max Size", Max(importer["maxTextureSize"])));
        var low = limits.FirstOrDefault(l => l.Max < side);
        return low.Where is null ? null
            : $"{texture} would grow to {growth.Width}×{growth.Height}, past its {low.Where} of {low.Max} in Unity, which would scale the whole sheet down; raise it to at least {side}";
    }

    /// <summary>The sheet and its <c>.meta</c> must be the bytes the preview read: anything else could have taken a cell.</summary>
    private static void CheckGrowthUnchanged(GameWriteBackPlan plan, GameSheetGrowth g, string when)
    {
        var full = FullPath(plan.Root, g.Texture);
        NoLinks(plan.Root, full + ".meta", g.Texture + ".meta");
        if (FileHash(full) != g.PngHash || FileHash(full + ".meta") != g.MetaHash)
            throw new GameWriteBackException($"{g.Texture} or its .meta changed {when}; nothing was written. Preview again.");
    }

    /// <summary>
    /// Streams the sheet into <paramref name="temp"/> at its grown size: new rows
    /// on top, new columns on the right, every old row copied
    /// <see cref="UnityGridGrowth.AddedTop"/> rows lower, existing redraws and
    /// new cells painted. Existing cells are re-hashed on the way, as any write does.
    /// </summary>
    /// <param name="existing">Ready cells of sprites the sheet has, their rects in the sheet as it is now.</param>
    /// <param name="added">New cells, their rects in the grown sheet.</param>
    private static void StageGrown(string full, string temp, string label, GameSheetGrowth g, List<GameWriteBackCell> existing,
        List<GameWriteBackCell> added, GameWriteBackPlan plan, GameWriteBackOptions options)
    {
        var growth = g.Growth;
        var sha = existing.ToDictionary(c => c.Sprite, _ => IncrementalHash.CreateHash(HashAlgorithmName.SHA256));
        try
        {
            using (var input = File.OpenRead(full))
            using (var rows = PngRows.Open(input, label, keepChunks: true))
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16))
            {
                if (rows.Width != growth.OldWidth || rows.Height != growth.OldHeight || !rows.HasAlpha)
                    throw new GameWriteBackException($"{label} is not the {growth.OldWidth}×{growth.OldHeight} RGBA sheet the preview read; nothing was written");
                if ((long)growth.Width * growth.Height * 4 > options.MaxDecodedBytes)
                    throw new GameWriteBackException($"{label}: growing it means more than the {options.MaxDecodedBytes:N0} bytes allowed");
                CheckWritable(rows, label, existing, options);
                // In the grown sheet: existing cells moved down with their rows, new ones where the plan put them.
                var paint = existing.Select(c => (Cell: c, At: SKRectI.Create(c.Cell.Left, c.Cell.Top + growth.AddedTop, c.Cell.Width, c.Cell.Height)))
                    .Concat(added.Select(c => (Cell: c, At: options.PaintAt?.Invoke(c.Cell) ?? c.Cell))).ToList();
                foreach (var (c, at) in paint)
                    if (at.Left < 0 || at.Top < 0 || at.Right > growth.Width || at.Bottom > growth.Height || at.Size != c.Cell.Size)
                        throw new GameWriteBackException($"{label}: {c.Name} would be painted outside the texture");

                using var writer = new PngRowWriter(output, growth.Width, growth.Height, rows.Chunks.Where(CopiesAcrossARewrite), alpha: true);
                var source = new byte[growth.OldWidth * 4];
                var row = new byte[growth.Width * 4];
                for (var y = 0; y < growth.Height; y++)
                {
                    Array.Clear(row);
                    var y0 = y - growth.AddedTop;
                    if (y0 >= 0)
                    {
                        rows.ReadRow(source);
                        foreach (var c in existing)
                            if (y0 >= c.Cell.Top && y0 < c.Cell.Bottom)
                                sha[c.Sprite].AppendData(source, c.Cell.Left * 4, c.Cell.Width * 4);
                        source.CopyTo(row, 0);
                    }
                    foreach (var (c, at) in paint)
                        if (y >= at.Top && y < at.Bottom)
                            Buffer.BlockCopy(c.Pixels!, (y - at.Top) * at.Width * 4, row, at.Left * 4, at.Width * 4);
                    writer.WriteRow(row);
                }
                rows.VerifyChunk();
                writer.Finish();
                output.Flush(flushToDisk: true);
            }
            foreach (var c in existing)
                if (Convert.ToHexStringLower(sha[c.Sprite].GetHashAndReset()) != plan.Expected[(c.TexturePath!, c.Sprite)])
                    throw new GameWriteBackException($"{c.Name} has changed in {label} since the preview; nothing was written");
        }
        finally
        {
            foreach (var h in sha.Values) h.Dispose();
        }
    }

    /// <summary>
    /// Decodes the grown sheet beside the original: every old pixel exactly
    /// <see cref="UnityGridGrowth.AddedTop"/> rows lower, unless a redraw covers
    /// it; every new cell as drawn; every other new pixel transparent.
    /// </summary>
    private static void ProveGrown(string full, string temp, string label, GameSheetGrowth g, List<GameWriteBackCell> existing, List<GameWriteBackCell> added)
    {
        var growth = g.Growth;
        using var a = File.OpenRead(full);
        using var b = File.OpenRead(temp);
        using var before = PngRows.Open(a, label);
        using var after = PngRows.Open(b, label + " (grown)");
        if (after.Width != growth.Width || after.Height != growth.Height || !after.HasAlpha)
            throw new GameWriteBackException($"{label}: the grown texture is not {growth.Width}×{growth.Height} RGBA; nothing was written");
        var cells = existing.Select(c => (c.Name, c.Pixels, At: SKRectI.Create(c.Cell.Left, c.Cell.Top + growth.AddedTop, c.Cell.Width, c.Cell.Height)))
            .Concat(added.Select(c => (c.Name, c.Pixels, At: c.Cell))).ToList();
        var w = growth.Width * 4;
        var old = new byte[growth.OldWidth * 4];
        var expect = new byte[w];
        var got = new byte[w];
        for (var y = 0; y < growth.Height; y++)
        {
            Array.Clear(expect);
            if (y >= growth.AddedTop)
            {
                before.ReadRow(old);
                old.CopyTo(expect, 0);
            }
            foreach (var (_, px, at) in cells)
                if (y >= at.Top && y < at.Bottom)
                    Buffer.BlockCopy(px!, (y - at.Top) * at.Width * 4, expect, at.Left * 4, at.Width * 4);
            after.ReadRow(got);
            var at0 = got.AsSpan().CommonPrefixLength(expect);
            if (at0 < w)
            {
                var x = at0 / 4;
                var inside = cells.FirstOrDefault(c => c.At.Contains(x, y));
                throw new GameWriteBackException(inside.Name is { } n
                    ? $"{label}: {n}'s cell did not come out as drawn at ({x}, {y}); nothing was written"
                    : $"{label}: growing changed pixel ({x}, {y}), outside every cell being written; nothing was written");
            }
        }
        before.VerifyChunk();
        after.VerifyChunk();
    }

    /// <summary>Stages the grown <c>.meta</c> beside the old one and checks it holds exactly the planned text.</summary>
    private static (string Full, string Temp, (long, DateTime) Stamp) StageGrownMeta(GameWriteBackPlan plan, GameSheetGrowth g)
    {
        var full = FullPath(plan.Root, g.Texture) + ".meta";
        NoLinks(plan.Root, full, g.Texture + ".meta");
        var stamp = Stamp(full);
        var temp = Path.Combine(Path.GetDirectoryName(full)!, "." + Path.GetFileName(full) + ".lightbox-write");
        ClearTemp(temp, g.Texture + ".meta");
        var bytes = new UTF8Encoding(false).GetBytes(g.Meta!);
        using (var fs = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            fs.Write(bytes);
            fs.Flush(flushToDisk: true);
        }
        if (!File.ReadAllBytes(temp).AsSpan().SequenceEqual(bytes))
            throw new GameWriteBackException($"{g.Texture}.meta did not stage as planned; nothing was written");
        return (full, temp, stamp);
    }

    /// <summary>The PNG landed taller: every record of a sprite on it moves down with its rows.</summary>
    private static void RecordGrown(GameSource source, GameSheetGrowth g)
    {
        if (g.Growth.AddedTop == 0) return;
        foreach (var f in source.Tracks.SelectMany(t => t.Frames))
            if (f.Cell is { Length: 4 } c && string.Equals(f.Texture, g.Guid, StringComparison.OrdinalIgnoreCase))
                c[1] += g.Growth.AddedTop;
    }

    /// <summary>The records the new sprites get once the <c>.meta</c> lands, by the drawing each was made for.</summary>
    /// <remarks>
    /// The drawing is the one the plan cut, carried on the cell: the document is
    /// live while the write runs, and looking it up again could find another.
    /// </remarks>
    private static Dictionary<string, GameSourceFrame> RecordsFor(GameSheetGrowth g, IEnumerable<GameWriteBackCell> added)
    {
        var byDrawing = new Dictionary<string, GameSourceFrame>(StringComparer.Ordinal);
        foreach (var c in added)
        {
            if (c.DrawingId is not { } drawing) continue;
            byDrawing[drawing] = new GameSourceFrame
            {
                Start = c.Frames[0],
                Texture = g.Guid,
                Sprite = c.Sprite,
                Name = c.Name,
                TexturePath = g.Texture,
                Cell = [c.Cell.Left, c.Cell.Top, c.Cell.Width, c.Cell.Height],
                Pivot = c.Pivot,
                CanvasOffset = [0, 0],
                SourceHash = HashPixels(c.Pixels!, c.Cell.Width * 4),
                Drawing = drawing,
                Length = 1,
                Unkeyed = true,
            };
        }
        return byDrawing;
    }
}
