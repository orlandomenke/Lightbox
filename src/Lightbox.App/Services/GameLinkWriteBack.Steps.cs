using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Lightbox.Core.Documents;
using Lightbox.Core.Export;
using Lightbox.Import.Unity;
using Lightbox.Raster;
using SkiaSharp;

namespace Lightbox.App.Services;

/// <remarks>
/// <para>
/// <b>Nothing is trusted that can be checked.</b> The texture written is the one
/// the project's own guid map names today, never the path in the document's
/// record; each cell must still be sliced exactly where the record says, must not
/// overlap another sprite's slice, and must still hash to what was read when the
/// clip was opened. Any of those failing stops the whole write.
/// </para>
/// <para>
/// <b>The atlas is never held whole.</b> It is read and rewritten a row at a time
/// (<see cref="PngRows"/>, <see cref="PngRowWriter"/>) into a hidden file beside
/// it — Unity ignores names starting with a dot — and the cells' hashes are taken
/// again on the way through, so a file changed after the preview still stops it.
/// </para>
/// <para>
/// <b>Then it is proved.</b> The written file is decoded again by the reader, an
/// independent path from the writer, beside the original: every pixel outside
/// the planned cells must be byte-identical and every pixel inside them must be
/// the new drawing. Only when every texture passes is anything replaced, each by
/// a rename, after its original is copied outside the project.
/// </para>
/// <para>
/// <b>A sheet with no real transparency keeps its background</b> (Q312). An
/// RGB file, or an RGBA file whose every pixel is opaque, has nothing a cleared
/// cell could be: the redraw is laid on the colour its four corners agree on,
/// and an RGB file is written back RGB. Corners that disagree (a checkerboard
/// painted into the pixels) leave no one colour to use, and the sheet is
/// refused with that reason. A sheet with any translucent pixel is written
/// exactly as drawn, as before.
/// </para>
/// <para>
/// <b>A frame with nothing drawn is left alone</b> — a write-back on a half-done
/// clip keeps the game's own sprites for the rest, so the game is never broken.
/// The <c>.meta</c> is never written; the <c>.anim</c> only for its sprite keys,
/// when the timing changed (GameLinkWriteBack.Timing.cs).
/// </para>
/// </remarks>
public static partial class GameLinkWriteBack
{
    private static GameWriteBackPlan PlanChecked(Doc doc, UnityProjectIndex index, GameWriteBackOptions options)
    {
        var expected = new Dictionary<(string, long), string>();
        var slices = new Dictionary<string, IReadOnlyList<SKRectI>>(StringComparer.OrdinalIgnoreCase);
        GameWriteBackPlan Refuse(string why) => new(index.Root, why, [], [], expected);

        if (doc.GameSource is not { } source) return Refuse("this document was not opened from a game clip");
        var scene = doc.Scene;
        if (scene.Width <= 0 || scene.Width > MaxCanvasSide || scene.Height <= 0 || scene.Height > MaxCanvasSide)
            return Refuse($"a {scene.Width}×{scene.Height} canvas is larger than any clip opens on");
        if (scene.Width != source.CanvasWidth || scene.Height != source.CanvasHeight || scene.Left != 0 || scene.Top != 0)
            return Refuse($"the canvas is {scene.Width}×{scene.Height} now and the clip was opened on {source.CanvasWidth}×{source.CanvasHeight}; every frame would land shifted, so nothing is written");
        var drawn = DrawnTrack(doc, orNull: true);
        if (drawn is null) return Refuse("the drawing layer the clip was opened with is gone");

        var notes = new List<string>();
        foreach (var t in source.Tracks.Where(t => t != drawn && t.Frames.Count > 0))
            notes.Add($"the renderer '{(t.Path.Length == 0 ? "root" : t.Path)}' has no drawing layer of its own and is not written");

        var layer = scene.Layers.First(l => l.Id == drawn.DrawingLayerId);

        using var cache = new FrameBitmapCache();
        cache.Rig = RigIndex.For(doc);
        cache.PoseResolver = (fr, cel) => Skinning.PoseFrameForRender(doc, fr, cel, cache.Rig);
        // What export leaves out, write-back leaves out: the placeholder is pinned.
        var skip = scene.Layers
            .Where(l => BackgroundRules.OmissionFor(l, scene.IsLayerVisible(l), BackgroundHandling.PaperOnly, false) is not null)
            .Select(l => l.Id).ToHashSet(StringComparer.Ordinal);

        // A sheet made by New game clip grows new sprites for new drawings (Q315).
        GameTimingChange timing;
        GameClipEdit? clipEdit;
        GameSheetGrowth? growth = null;
        List<GameWriteBackCell> added = [];
        if (source.Grid is { } grid)
        {
            string? refused;
            (refused, timing, clipEdit, growth, added) = PlanGrowth(doc, source, grid, drawn, layer, index, notes, cache, skip);
            if (refused is not null) return new GameWriteBackPlan(index.Root, refused, [], notes, expected);
        }
        else (timing, clipEdit) = PlanTiming(doc, source, drawn, layer, index, notes);
        // An older record can only find drawings at the frames the clip opened
        // with; after a re-time those show other drawings, and a cell would be
        // written with its neighbour's. Stop rather than guess.
        if (!Tracked(drawn) && drawn.Frames.Count > 0 && timing.Status == GameTimingStatus.NotWritten)
            return new GameWriteBackPlan(index.Root,
                "this clip was opened before Lightbox could follow a re-time, and its drawing layer has been re-timed since, so its drawings cannot be matched to their sprites; reopen the clip to write it back",
                [], notes, expected, timing: timing);

        // One entry per sprite, with every exposure that shows it. A clip opened
        // since timing write-back finds each sprite's drawing by id, wherever a
        // re-time or a cel drag has put it: a swap must not write each drawing
        // into the other's cell. An older one has only the frames it opened with.
        var groups = new List<(GameSourceFrame Record, List<int> Starts)>();
        var exposures = Tracked(drawn)
            ? ShownOn(layer, scene.FrameCount, drawn).Where(s => s.Record is not null).Select(s => (Record: s.Record!, s.Start))
            : drawn.Frames.Select(f => (Record: f, f.Start));
        foreach (var (f, start) in exposures)
        {
            var at = f.Texture is null ? -1 : groups.FindIndex(g => string.Equals(g.Record.Texture, f.Texture, StringComparison.OrdinalIgnoreCase) && g.Record.Sprite == f.Sprite);
            if (at >= 0) groups[at].Starts.Add(start);
            else groups.Add((f, [start]));
        }

        var cells = new List<GameWriteBackCell>();
        foreach (var (record, starts) in groups)
        {
            var name = record.Name ?? (record.Texture is null ? "a blank key" : $"sprite {record.Sprite}");
            GameWriteBackCell Make(GameWriteBackStatus status, string? reason, SKRectI rect = default, string? tex = null,
                IReadOnlyList<string>? shared = null, byte[]? px = null, (int, int, int, int) over = default, byte[]? drawn = null) =>
                new(name, record.Sprite, tex ?? record.TexturePath, rect, starts, status, reason, shared ?? [], px, over,
                    Drawn: drawn ?? px, Pivot: record.Pivot is { Length: 2 } pv ? [.. pv] : null);

            if (record.Texture is null)
            {
                // On a grown sheet a blank key is just a key: the timing says it,
                // and a drawing put on it is one of the new cells.
                if (growth is null) cells.Add(Make(GameWriteBackStatus.Skipped, "a blank key; nothing to write"));
                continue;
            }
            if (record.Cell is not { Length: 4 } c || record.CanvasOffset is not { Length: 2 } o)
            {
                cells.Add(Make(GameWriteBackStatus.Skipped, "its sprite could not be found when the clip was opened"));
                continue;
            }
            if (c[0] < 0 || c[1] < 0 || c[2] <= 0 || c[3] <= 0 || o[0] < 0 || o[1] < 0 || (long)o[0] + c[2] > scene.Width || (long)o[1] + c[3] > scene.Height)
                return Refuse($"{name}: the record places its cell outside the canvas; the document's link record is damaged");
            var rect = SKRectI.Create(c[0], c[1], c[2], c[3]);
            var place = SKRectI.Create(o[0], o[1], c[2], c[3]);
            if (record.SourceHash is null)
            {
                cells.Add(Make(GameWriteBackStatus.Skipped, "its texture was read approximately when the clip was opened, so it cannot be rewritten exactly", rect));
                continue;
            }

            // The project as it is today: the guid map names the file, the .meta names the cell.
            var sprite = new UnitySpriteRef(record.Texture.ToLowerInvariant(), record.Sprite);
            var res = index.Resolve(sprite);
            var shared = index.ClipsUsing(sprite).Where(p => !string.Equals(p, source.Clip, StringComparison.OrdinalIgnoreCase)).ToList();
            if (!res.Resolved)
            {
                cells.Add(Make(GameWriteBackStatus.Stale, $"the sprite cannot be found in the project now: {res.Problem}", rect, shared: shared));
                continue;
            }
            if (SlicingProblem(res, record.TexturePath, rect) is { } sliced)
            {
                cells.Add(Make(GameWriteBackStatus.Stale, sliced, rect, res.TexturePath, shared));
                continue;
            }
            slices[res.TexturePath!] = [.. res.Texture!.Slices.Select(n => SKRectI.Create(n.UnityX, n.Top, n.Width, n.Height))];

            // ---- the drawing, at each exposure that shows it ----------------------
            byte[]? pixels = null;
            (int L, int T, int R, int B) over = default;
            var conflict = false;
            foreach (var st in starts.Where(st => st < scene.FrameCount))
            {
                var (px, ov) = Cut(scene, cache, st, skip, place);
                over = (Math.Max(over.L, ov.L), Math.Max(over.T, ov.T), Math.Max(over.R, ov.R), Math.Max(over.B, ov.B));
                if (pixels is null) pixels = px;
                else if (!pixels.AsSpan().SequenceEqual(px)) conflict = true;
            }
            if (pixels is null)
            {
                cells.Add(Make(GameWriteBackStatus.Skipped, $"the document no longer reaches frame {starts[0] + 1}", rect, res.TexturePath, shared));
                continue;
            }
            var hasOverflow = over != default;
            var empty = pixels.AsSpan().IndexOfAnyExcept((byte)0) < 0;
            if (conflict)
                cells.Add(Make(GameWriteBackStatus.Conflict,
                    $"it shows on frames {string.Join(", ", starts.Select(x => x + 1))} with different drawings, and one cell holds one drawing",
                    rect, res.TexturePath, shared, over: over, drawn: pixels));
            else if (hasOverflow && !options.ClipOverflow)
                cells.Add(Make(GameWriteBackStatus.Overflow, $"{name} draws {OverflowText(over)}", rect, res.TexturePath, shared, over: over, drawn: pixels));
            else if (empty)
                cells.Add(Make(GameWriteBackStatus.NotDrawn, "nothing is drawn for it yet; the game keeps its sprite", rect, res.TexturePath, shared, over: over));
            else
            {
                cells.Add(Make(GameWriteBackStatus.Ready, hasOverflow ? $"clipped: it drew {OverflowText(over)}" : null,
                    rect, res.TexturePath, shared, pixels, over));
                expected[(res.TexturePath!, record.Sprite)] = record.SourceHash;
            }
        }

        // ---- freshness: each Ready cell's pixels on disk, now ----------------------
        var readyByTexture = cells.Where(x => x.Status == GameWriteBackStatus.Ready)
            .GroupBy(x => x.TexturePath!, StringComparer.OrdinalIgnoreCase).ToList();
        var backgrounds = new Dictionary<string, GameWriteBackBackground>(StringComparer.OrdinalIgnoreCase);
        var mixed = new List<string>();
        foreach (var group in readyByTexture)
        {
            string? problem = null;
            Dictionary<long, string>? hashes = null;
            Dictionary<long, byte[]>? current = null;
            GameWriteBackBackground? background = null;
            try
            {
                using var stream = File.OpenRead(FullPath(index.Root, group.Key));
                using var rows = PngRows.Open(stream, group.Key);
                CheckWritable(rows, group.Key, group.ToList(), options);
                var surround = new SheetSurround(rows, slices.GetValueOrDefault(group.Key) ?? []);
                (hashes, current) = ReadCells(rows, group.ToList(), surround);
                // A redraw with no see-through pixel needs no background, so a
                // sheet without one still takes it, as it always did. A grown
                // sheet is Lightbox's own, made transparent: its alpha always means something.
                if (growth is not null && string.Equals(growth.Texture, group.Key, StringComparison.OrdinalIgnoreCase)) background = null;
                else try { background = surround.Background(group.Key); }
                catch (GameWriteBackException) when (group.All(c => Opaque(c.Pixels!))) { background = null; }
            }
            catch (Exception e) when (e is FormatException or IOException or UnauthorizedAccessException or GameWriteBackException)
            {
                problem = e.Message;
                if (e is MixedBackgroundException) mixed.Add(group.Key);
            }
            foreach (var cell in group)
            {
                var i = cells.IndexOf(cell);
                if (problem is not null)
                    cells[i] = cell with { Status = GameWriteBackStatus.Stale, Reason = $"the texture cannot be rewritten: {problem}", Pixels = null };
                else if (hashes![cell.Sprite] != expected[(group.Key, cell.Sprite)])
                    cells[i] = cell with { Status = GameWriteBackStatus.Stale, Reason = $"{cell.Name} has changed in {group.Key} since the clip was opened; writing would overwrite that change", Pixels = null };
                if (problem is not null || hashes![cell.Sprite] != expected[(group.Key, cell.Sprite)])
                    expected.Remove((group.Key, cell.Sprite));
                if (current is not null) cells[i] = cells[i] with { Current = current[cell.Sprite] };
                // What is written, and pictured, is the redraw on the sheet's own colour.
                if (background is not null && cells[i] is { Status: GameWriteBackStatus.Ready, Pixels: { } px } ready)
                {
                    var laid = OnBackground(px, background);
                    cells[i] = ready with { Pixels = laid, Drawn = laid };
                }
            }
            if (background is not null && cells.Any(x => x.Status == GameWriteBackStatus.Ready
                    && string.Equals(x.TexturePath, group.Key, StringComparison.OrdinalIgnoreCase)))
            {
                backgrounds[group.Key] = background;
                notes.Add($"{group.Key} has no transparency{(background.AlphaChannel ? "" : " (an RGB file, and it stays one)")}, "
                    + $"so each redraw is laid on its background colour, {background.Hex}, read off its corners");
            }
        }

        // ---- what the game shows now, for every other cell the dialog lists --------
        // Best effort: a cell the reader cannot reach is simply shown blank, and
        // decides nothing — whether it is written was settled above.
        foreach (var group in cells.Where(x => x.Status != GameWriteBackStatus.Ready && x.Current is null
                         && x.TexturePath is not null && x.Cell.Width > 0 && x.Cell.Height > 0)
                     .GroupBy(x => x.TexturePath!, StringComparer.OrdinalIgnoreCase).ToList())
        {
            try
            {
                using var stream = File.OpenRead(FullPath(index.Root, group.Key));
                using var rows = PngRows.Open(stream, group.Key);
                var reachable = group.Where(c => c.Cell.Right <= rows.Width && c.Cell.Bottom <= rows.Height)
                    .DistinctBy(c => c.Sprite).ToList();
                if (reachable.Count == 0 || (long)reachable.Max(c => c.Cell.Bottom) * rows.Width * 4 > options.MaxDecodedBytes) continue;
                var (_, current) = ReadCells(rows, reachable);
                foreach (var cell in group)
                    if (current.TryGetValue(cell.Sprite, out var px) && reachable.Any(r => r.Sprite == cell.Sprite && r.Cell == cell.Cell))
                        cells[cells.IndexOf(cell)] = cell with { Current = px };
            }
            catch (Exception e) when (e is FormatException or IOException or UnauthorizedAccessException or GameWriteBackException or ArgumentException)
            {
            }
        }

        // New sprites last: they have no cell on disk to check or picture yet.
        cells.AddRange(added);
        return new GameWriteBackPlan(index.Root, null, cells, notes, expected, backgrounds, slices, timing, clipEdit)
        {
            MixedBackground = mixed,
            Growth = growth,
        };
    }

    private static GameWriteBackResult WriteChecked(Doc doc, GameWriteBackPlan plan, GameWriteBackOptions options)
    {
        if (!plan.CanWrite)
            throw new GameWriteBackException(plan.Refused
                ?? (plan.Blockers.FirstOrDefault() is { } b ? $"{b.Name}: {b.Reason}"
                    : plan.Timing.Blocks ? $"{plan.Timing.Clip}: {plan.Timing.Reason}" : "nothing is drawn to write"));
        if (doc.GameSource is null) throw new GameWriteBackException("this document was not opened from a game clip");

        var ready = plan.Cells.Where(c => c.Status == GameWriteBackStatus.Ready).ToList();
        var staged = new List<(string Rel, string Full, string Temp, (long, DateTime) Stamp)>();
        var replaced = new List<string>();
        string? clipWritten = null;
        try
        {
            var fresh = RecheckSlicing(plan, ready.Where(c => !c.Added), doc);
            var growth = plan.Growth;
            if (growth is not null) CheckGrowthUnchanged(plan, growth, "since the preview");

            // ---- stage and prove every texture before replacing any ------------------
            foreach (var group in ready.GroupBy(c => c.TexturePath!, StringComparer.OrdinalIgnoreCase))
            {
                var cells = group.ToList();
                var full = FullPath(plan.Root, group.Key);
                var temp = Path.Combine(Path.GetDirectoryName(full)!, "." + Path.GetFileName(full) + ".lightbox-write");
                ClearTemp(temp, group.Key);
                var stamp = Stamp(full);
                staged.Add((group.Key, full, temp, stamp));
                if (growth is not null && string.Equals(growth.Texture, group.Key, StringComparison.OrdinalIgnoreCase))
                {
                    var existing = cells.Where(c => !c.Added).ToList();
                    var added = cells.Where(c => c.Added).ToList();
                    StageGrown(full, temp, group.Key, growth, existing, added, plan, options);
                    ProveGrown(full, temp, group.Key, growth, existing, added);
                    continue;
                }
                if (cells.Any(c => c.Added)) throw new GameWriteBackException($"{group.Key}: a new sprite outside the clip's own sheet; nothing was written");
                Stage(full, temp, group.Key, cells, plan, options);
                Prove(full, temp, group.Key, cells);
            }
            // The grown sheet's .meta after the sheet: the old rects describe the
            // old sprites in a taller texture, so the sheet alone landing is safe.
            if (growth?.Meta is not null)
            {
                var (full, temp, stamp) = StageGrownMeta(plan, growth);
                staged.Add((growth.Texture + ".meta", full, temp, stamp));
            }
            // Once more, as late as it can be: Unity reimporting between the
            // preview and the press is what this is for.
            if (growth is not null) CheckGrowthUnchanged(plan, growth, "while it was being rewritten");
            // The clip last, so a refused rename leaves its timing the one thing unwritten.
            if (plan.ClipEdit is { } edit)
            {
                var (full, temp, stamp) = StageClip(plan, edit, fresh);
                staged.Add((edit.Path, full, temp, stamp));
            }

            // ---- copy each original out, then replace ------------------------------
            // A folder of its own per write, never reused: a second write-back's
            // copy must not replace the first one's, which holds the true original.
            var backups = new List<string>();
            if (options.BackupDirectory is { } root)
            {
                var dir = Path.Combine(root, DateTime.Now.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture)
                    + "-" + System.Guid.NewGuid().ToString("N")[..8]);
                foreach (var st in staged)
                {
                    var to = Path.Combine(dir, st.Rel.Replace('/', Path.DirectorySeparatorChar));
                    Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                    File.Copy(st.Full, to, overwrite: false);
                    backups.Add(to);
                }
            }
            foreach (var st in staged)
                if (Stamp(st.Full) != st.Stamp)
                    throw new GameWriteBackException($"{st.Rel} changed while it was being rewritten; nothing was written");
            // Each rename is atomic, but two of them are not: the record follows
            // each texture the moment it lands, so if a later one is refused (the
            // file held open by Unity or a scanner), the record still matches disk.
            Dictionary<string, GameSourceFrame>? addedRecords = null;
            foreach (var st in staged)
            {
                File.Move(st.Temp, st.Full, overwrite: true);
                replaced.Add(st.Rel);
                if (plan.ClipEdit is { } landed && st.Rel == landed.Path)
                {
                    RecordTiming(DrawnTrack(doc), landed, addedRecords);
                    clipWritten = landed.Path;
                    continue;
                }
                if (growth is not null && st.Rel == growth.Texture + ".meta")
                {
                    // The new sprites exist now: the record knows them at once, as
                    // unkeyed, so a clip rename refused next is followed by keying
                    // them, never by minting them a second time.
                    addedRecords = RecordsFor(growth, ready.Where(c => c.Added));
                    DrawnTrack(doc).Frames.AddRange(addedRecords.Values);
                    continue;
                }
                if (growth is not null && string.Equals(st.Rel, growth.Texture, StringComparison.OrdinalIgnoreCase))
                    RecordGrown(doc.GameSource, growth);
                foreach (var c in ready.Where(c => string.Equals(c.TexturePath, st.Rel, StringComparison.OrdinalIgnoreCase)))
                {
                    var hash = HashPixels(c.Pixels!, c.Cell.Width * 4);
                    foreach (var f in doc.GameSource.Tracks.SelectMany(t => t.Frames))
                        if (f.Sprite == c.Sprite && string.Equals(f.TexturePath, c.TexturePath, StringComparison.OrdinalIgnoreCase))
                            f.SourceHash = hash;
                }
            }
            return new GameWriteBackResult(replaced.Where(r => r != clipWritten && !r.EndsWith(".meta", StringComparison.OrdinalIgnoreCase)).ToList(),
                backups, ready, clipWritten);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException or ArgumentException)
        {
            throw new GameWriteBackException(replaced.Count == 0
                ? $"the write-back stopped: {e.Message}"
                : $"the write-back stopped part-way: {string.Join(", ", replaced)} written, the rest not ({e.Message}); the document records what was written", e)
            { Replaced = replaced };
        }
        catch (GameWriteBackException e) when (replaced.Count > 0)
        {
            throw new GameWriteBackException($"{e.Message} — after {string.Join(", ", replaced)} had been written; the document records what was written", e)
            { Replaced = replaced };
        }
        finally
        {
            foreach (var st in staged)
                try { if (File.Exists(st.Temp)) File.Delete(st.Temp); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    // ---- helpers ---------------------------------------------------------------------

    /// <summary>
    /// The track whose drawing layer is written: the first whose layer still
    /// exists. The plan and the write both ask this, so a record the write adds
    /// lands on the track the plan read.
    /// </summary>
    private static GameSourceTrack DrawnTrack(Doc doc) => DrawnTrack(doc, orNull: false)!;

    private static GameSourceTrack? DrawnTrack(Doc doc, bool orNull)
    {
        var found = doc.GameSource?.Tracks.FirstOrDefault(t => t.DrawingLayerId is { } id && doc.Scene.Layers.Exists(l => l.Id == id));
        return found ?? (orNull ? null : throw new GameWriteBackException("the drawing layer the clip was opened with is gone"));
    }

    /// <summary>
    /// Why a resolved sprite can no longer take a write at <paramref name="rect"/>,
    /// or null: another file, another slicing, or another sprite's slice overlapping it.
    /// </summary>
    private static string? SlicingProblem(UnitySpriteResolution res, string? texturePath, SKRectI rect)
    {
        var s = res.Slice!;
        // A sprite the reader could not use is one the overlap check cannot see,
        // and Unity allows overlapping slices: refuse rather than guess it is clear.
        if (res.Texture!.Problems.Count > 0)
            return $"the texture's slicing has a sprite this build cannot read ({res.Texture.Problems[0]}), so it cannot be shown that writing leaves it alone";
        if (!string.Equals(res.TexturePath, texturePath, StringComparison.OrdinalIgnoreCase))
            return $"the clip was opened from {texturePath} and the project keeps this sprite in {res.TexturePath} now";
        if (s.UnityX != rect.Left || s.Top != rect.Top || s.Width != rect.Width || s.Height != rect.Height)
            return "the sprite has been sliced differently since the clip was opened";
        var overlap = res.Texture!.Slices.FirstOrDefault(n => n.InternalId != s.InternalId
            && SKRectI.Create(n.UnityX, n.Top, n.Width, n.Height).IntersectsWith(rect));
        return overlap is null ? null : $"its cell overlaps {overlap.Name}'s; writing it would change {overlap.Name} too";
    }

    /// <summary>
    /// The slicing again, from a scan made now: a re-slice in Unity between the
    /// preview and the confirm leaves the old cell's pixels alone, so the hash
    /// cannot see it.
    /// </summary>
    private static UnityProjectIndex RecheckSlicing(GameWriteBackPlan plan, IEnumerable<GameWriteBackCell> ready, Doc doc)
    {
        var index = UnityProjectScanner.Scan(plan.Root);
        var guids = doc.GameSource!.Tracks.SelectMany(t => t.Frames)
            .Where(f => f.Texture is not null && f.TexturePath is not null)
            .GroupBy(f => (Path: f.TexturePath!.ToLowerInvariant(), f.Sprite))
            .ToDictionary(g => g.Key, g => g.First().Texture!.ToLowerInvariant());
        foreach (var c in ready)
        {
            if (!guids.TryGetValue((c.TexturePath!.ToLowerInvariant(), c.Sprite), out var guid))
                throw new GameWriteBackException($"{c.Name}: the document no longer records this sprite; nothing was written");
            var res = index.Resolve(new UnitySpriteRef(guid, c.Sprite));
            var problem = res.Resolved ? SlicingProblem(res, c.TexturePath, c.Cell) : $"the sprite cannot be found in the project now: {res.Problem}";
            if (problem is not null)
                throw new GameWriteBackException($"{c.Name}: {problem}, since the preview; nothing was written");
        }
        return index;
    }

    internal static string FullPath(string root, string rel)
    {
        var full = UnityProjectScanner.Inside(root, rel)
            ?? throw new GameWriteBackException($"{rel}: the path leaves the project");
        if (!full.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
            throw new GameWriteBackException($"{rel}: only PNG textures are written");
        if (UnityProjectScanner.IsLink(full))
            throw new GameWriteBackException($"{rel}: the texture is a link; links are not followed");
        NoLinks(root, full, rel);
        return full;
    }

    /// <summary>Refuses a file that is a link, or has one on the way to it from the root.</summary>
    private static void NoLinks(string root, string full, string rel)
    {
        if (UnityProjectScanner.IsLink(full))
            throw new GameWriteBackException($"{rel}: the file is a link; links are not followed");
        // Every folder between the root and the file too: a folder swapped for a
        // junction since the scan would otherwise be followed out of the project.
        var top = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        for (var d = Path.GetDirectoryName(full); d is not null && d.Length > top.Length; d = Path.GetDirectoryName(d))
            if (UnityProjectScanner.IsLink(d))
                throw new GameWriteBackException($"{rel}: a folder on the way to it is a link; links are not followed");
    }

    /// <summary>The largest canvas a clip opens on (<see cref="UnityClipImportOptions.MaxCanvasSide"/>).</summary>
    private static readonly int MaxCanvasSide = new UnityClipImportOptions().MaxCanvasSide;

    /// <summary>
    /// Makes way for the staging file: a leftover plain file is removed; a link,
    /// even a dangling one, or a folder is refused. The file is then created new,
    /// which fails on anything that appeared in between.
    /// </summary>
    internal static void ClearTemp(string temp, string label)
    {
        var info = new FileInfo(temp);
        if (info.LinkTarget is not null || Directory.Exists(temp))
            throw new GameWriteBackException($"{label}: a link or folder is in the way of the temporary file");
        if (info.Exists) info.Delete();
    }

    /// <summary>
    /// The chunks a rewrite may carry over (PNG spec 14.2): the known colour and
    /// physical ones, and unknown ones marked safe to copy (fourth letter lower
    /// case). Anything else describes the old image data, an animation control
    /// say, and would be wrong beside the new.
    /// </summary>
    private static bool CopiesAcrossARewrite(PngChunk c) =>
        c.Type is "PLTE" or "gAMA" or "cHRM" or "sRGB" or "iCCP" or "sBIT" or "pHYs"
        || (c.Type.Length == 4 && char.IsLower(c.Type[3]));

    private static (long, DateTime) Stamp(string full)
    {
        var info = new FileInfo(full);
        return (info.Length, info.LastWriteTimeUtc);
    }

    private static string OverflowText((int L, int T, int R, int B) o)
    {
        var parts = new List<string>();
        if (o.L > 0) parts.Add($"{o.L} px past its cell on the left");
        if (o.T > 0) parts.Add($"{o.T} px past its cell at the top");
        if (o.R > 0) parts.Add($"{o.R} px past its cell on the right");
        if (o.B > 0) parts.Add($"{o.B} px past its cell at the bottom");
        return string.Join(", ", parts);
    }

    private static void CheckWritable(PngRows rows, string label, List<GameWriteBackCell> cells, GameWriteBackOptions options)
    {
        foreach (var c in cells)
            if (c.Cell.Right > rows.Width || c.Cell.Bottom > rows.Height)
                throw new GameWriteBackException($"{label} is {rows.Width}×{rows.Height}, smaller than {c.Name}'s cell reaches");
        if ((long)rows.Height * rows.Width * 4 > options.MaxDecodedBytes)
            throw new GameWriteBackException($"{label}: rewriting it means decoding more than the {options.MaxDecodedBytes:N0} bytes allowed");
    }

    /// <summary>
    /// Each cell's rows as stored, and their hash — the same bytes, in the same
    /// order, as opening hashed. With a <paramref name="surround"/>, every row is
    /// read, so the sheet's background is judged on the way.
    /// </summary>
    private static (Dictionary<long, string> Hashes, Dictionary<long, byte[]> Pixels) ReadCells(PngRows rows, List<GameWriteBackCell> cells,
        SheetSurround? surround = null)
    {
        var sha = cells.ToDictionary(c => c.Sprite, _ => IncrementalHash.CreateHash(HashAlgorithmName.SHA256));
        try
        {
            var pixels = cells.ToDictionary(c => c.Sprite, c => new byte[c.Cell.Width * c.Cell.Height * 4]);
            var bottom = surround is null ? cells.Max(c => c.Cell.Bottom) : rows.Height;
            var row = new byte[rows.Width * 4];
            for (var y = 0; y < bottom; y++)
            {
                rows.ReadRow(row);
                surround?.Take(y, row);
                foreach (var c in cells)
                    if (y >= c.Cell.Top && y < c.Cell.Bottom)
                    {
                        sha[c.Sprite].AppendData(row, c.Cell.Left * 4, c.Cell.Width * 4);
                        Buffer.BlockCopy(row, c.Cell.Left * 4, pixels[c.Sprite], (y - c.Cell.Top) * c.Cell.Width * 4, c.Cell.Width * 4);
                    }
            }
            rows.VerifyChunk();
            return (sha.ToDictionary(kv => kv.Key, kv => Convert.ToHexStringLower(kv.Value.GetHashAndReset())), pixels);
        }
        finally
        {
            foreach (var h in sha.Values) h.Dispose();
        }
    }

    private static string HashPixels(byte[] pixels, int stride)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (var o = 0; o < pixels.Length; o += stride) sha.AppendData(pixels, o, stride);
        return Convert.ToHexStringLower(sha.GetHashAndReset());
    }

    /// <summary>
    /// Renders one timeline frame as export sees it and cuts out the cell,
    /// unpremultiplied, with how far ink reaches past it on each side.
    /// </summary>
    private static (byte[] Pixels, (int L, int T, int R, int B) Over) Cut(Scene scene, FrameBitmapCache cache, int frame,
        HashSet<string> skip, SKRectI place)
    {
        using var image = SpriteSheetExporter.ComposeFrame(scene, cache, frame, skip);
        var info = new SKImageInfo(scene.Width, scene.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        using var bmp = new SKBitmap(info);
        if (!image.ReadPixels(info, bmp.GetPixels(), bmp.RowBytes, 0, 0))
            throw new GameWriteBackException($"frame {frame + 1} could not be rendered");

        var stride = bmp.RowBytes;
        var all = new byte[stride * scene.Height];
        Marshal.Copy(bmp.GetPixels(), all, 0, all.Length);

        int minX = int.MaxValue, minY = int.MaxValue, maxX = -1, maxY = -1;
        for (var y = 0; y < scene.Height; y++)
        {
            var inRows = y >= place.Top && y < place.Bottom;
            for (var x = 0; x < scene.Width; x++)
            {
                if (inRows && x >= place.Left && x < place.Right) continue;
                if (all[y * stride + x * 4 + 3] == 0) continue;
                minX = Math.Min(minX, x); maxX = Math.Max(maxX, x);
                minY = Math.Min(minY, y); maxY = Math.Max(maxY, y);
            }
        }
        var over = maxX < 0 ? default : (
            Math.Max(0, place.Left - minX),
            Math.Max(0, place.Top - minY),
            Math.Max(0, maxX + 1 - place.Right),
            Math.Max(0, maxY + 1 - place.Bottom));

        var w = place.Width * 4;
        var cell = new byte[w * place.Height];
        for (var y = 0; y < place.Height; y++)
            Buffer.BlockCopy(all, (place.Top + y) * stride + place.Left * 4, cell, y * w, w);
        // A fully transparent pixel carries no colour; store it as zero so a cell
        // compares and hashes the same however the composite left it.
        for (var i = 0; i < cell.Length; i += 4)
            if (cell[i + 3] == 0) cell[i] = cell[i + 1] = cell[i + 2] = 0;
        return (cell, over);
    }

    /// <summary>
    /// Streams the texture into <paramref name="temp"/> with each cell replaced,
    /// re-hashing the cells on the way: a cell that no longer matches the plan stops it.
    /// </summary>
    private static void Stage(string full, string temp, string label, List<GameWriteBackCell> cells, GameWriteBackPlan plan, GameWriteBackOptions options)
    {
        var sha = cells.ToDictionary(c => c.Sprite, _ => IncrementalHash.CreateHash(HashAlgorithmName.SHA256));
        try
        {
            using (var input = File.OpenRead(full))
            using (var rows = PngRows.Open(input, label, keepChunks: true))
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16))
            {
                CheckWritable(rows, label, cells, options);
                var paint = cells.Select(c => (Cell: c, At: options.PaintAt?.Invoke(c.Cell) ?? c.Cell)).ToList();
                foreach (var (c, at) in paint)
                    if (at.Left < 0 || at.Top < 0 || at.Right > rows.Width || at.Bottom > rows.Height || at.Size != c.Cell.Size)
                        throw new GameWriteBackException($"{label}: {c.Name} would be painted outside the texture");

                // The background again, from the rows being rewritten: a sheet
                // repainted since the preview would take a redraw laid on the old colour.
                var surround = new SheetSurround(rows, plan.Slices.GetValueOrDefault(label) ?? []);
                using (var writer = new PngRowWriter(output, rows.Width, rows.Height, rows.Chunks.Where(CopiesAcrossARewrite), alpha: rows.HasAlpha))
                {
                    var row = new byte[rows.Width * 4];
                    for (var y = 0; y < rows.Height; y++)
                    {
                        rows.ReadRow(row);
                        surround.Take(y, row);
                        foreach (var c in cells)
                            if (y >= c.Cell.Top && y < c.Cell.Bottom)
                                sha[c.Sprite].AppendData(row, c.Cell.Left * 4, c.Cell.Width * 4);
                        foreach (var (c, at) in paint)
                            if (y >= at.Top && y < at.Bottom)
                                Buffer.BlockCopy(c.Pixels!, (y - at.Top) * at.Width * 4, row, at.Left * 4, at.Width * 4);
                        writer.WriteRow(row);
                    }
                    rows.VerifyChunk();
                    string now;
                    try { now = surround.Background(label)?.Hex ?? "transparent"; }
                    catch (GameWriteBackException) { now = "no one colour"; }
                    var then = plan.Backgrounds.TryGetValue(label, out var bg) ? bg.Hex : "transparent";
                    // Fully opaque redraws on a sheet the plan laid nothing on land
                    // the same whatever surrounds them, so only a laid or
                    // see-through redraw depends on the background staying put.
                    var depends = then != "transparent" || cells.Any(c => !Opaque(c.Pixels!));
                    if (depends && now != then)
                        throw new GameWriteBackException($"{label}'s background has changed since the preview ({then} then, {now} now); nothing was written");
                    writer.Finish();
                }
                output.Flush(flushToDisk: true);
            }
            foreach (var c in cells)
                if (Convert.ToHexStringLower(sha[c.Sprite].GetHashAndReset()) != plan.Expected[(c.TexturePath!, c.Sprite)])
                    throw new GameWriteBackException($"{c.Name} has changed in {label} since the preview; nothing was written");
        }
        finally
        {
            foreach (var h in sha.Values) h.Dispose();
        }
    }

    /// <summary>
    /// Decodes the staged file beside the original: outside the planned cells
    /// every byte must match the original, inside them the new drawing.
    /// </summary>
    private static void Prove(string full, string temp, string label, List<GameWriteBackCell> cells)
    {
        using var a = File.OpenRead(full);
        using var b = File.OpenRead(temp);
        using var before = PngRows.Open(a, label);
        using var after = PngRows.Open(b, label + " (rewritten)");
        if (before.Width != after.Width || before.Height != after.Height || before.HasAlpha != after.HasAlpha)
            throw new GameWriteBackException($"{label}: the rewritten texture is not the same size or kind; nothing was written");
        var w = before.Width * 4;
        var rowA = new byte[w];
        var rowB = new byte[w];
        var expect = new byte[w];
        for (var y = 0; y < before.Height; y++)
        {
            before.ReadRow(rowA);
            after.ReadRow(rowB);
            rowA.CopyTo(expect, 0);
            foreach (var c in cells)
                if (y >= c.Cell.Top && y < c.Cell.Bottom)
                    Buffer.BlockCopy(c.Pixels!, (y - c.Cell.Top) * c.Cell.Width * 4, expect, c.Cell.Left * 4, c.Cell.Width * 4);
            var at = rowB.AsSpan().CommonPrefixLength(expect);
            if (at < w)
            {
                // A change outside every cell is the one that touches someone
                // else's sprite, so it is the one named when the row has both.
                var bad = Enumerable.Range(at / 4, before.Width - at / 4)
                    .Where(x => !rowB.AsSpan(x * 4, 4).SequenceEqual(expect.AsSpan(x * 4, 4))).ToList();
                var outside = bad.Where(x => !cells.Any(c => c.Cell.Contains(x, y))).Cast<int?>().FirstOrDefault();
                throw new GameWriteBackException(outside is { } ox
                    ? $"{label}: the rewrite changed pixel ({ox}, {y}), outside every cell being written; nothing was written"
                    : $"{label}: {cells.First(c => c.Cell.Contains(bad[0], y)).Name}'s cell did not come out as drawn at ({bad[0]}, {y}); nothing was written");
            }
        }
        before.VerifyChunk();
        after.VerifyChunk();
    }

    /// <summary>
    /// <paramref name="rgba"/> (unpremultiplied) laid over an opaque colour:
    /// what a sheet with no transparency shows for it. Every alpha comes out 255.
    /// </summary>
    /// <summary>True when every pixel of <paramref name="rgba"/> has alpha 255.</summary>
    internal static bool Opaque(byte[] rgba)
    {
        for (var i = 3; i < rgba.Length; i += 4)
            if (rgba[i] != 255) return false;
        return true;
    }

    internal static byte[] OnBackground(byte[] rgba, GameWriteBackBackground bg)
    {
        var o = new byte[rgba.Length];
        for (var i = 0; i < rgba.Length; i += 4)
        {
            int a = rgba[i + 3], k = 255 - a;
            o[i] = (byte)((rgba[i] * a + bg.R * k + 127) / 255);
            o[i + 1] = (byte)((rgba[i + 1] * a + bg.G * k + 127) / 255);
            o[i + 2] = (byte)((rgba[i + 2] * a + bg.B * k + 127) / 255);
            o[i + 3] = 255;
        }
        return o;
    }

    /// <summary>
    /// Judges, a row at a time, whether a sheet has real transparency and, if
    /// not, what colour surrounds its sprites (Q312): the sheet's edge, the way
    /// <c>StripSlicer.Occupancy</c> reads a background off its corners.
    /// </summary>
    /// <remarks>
    /// The whole edge rather than four corners, because a painted checkerboard
    /// can put the same square on every corner it is asked about, and never on
    /// every pixel of its edge. A pixel inside a slice is a sprite's, and a
    /// write-back may have inked it, so only the edge outside every slice is
    /// read; when slices cover all of it (a grid cut to the edges) the four
    /// corners decide, as the slicer's own reading would.
    /// </remarks>
    /// <param name="slices">Every sprite's rect on the sheet, top-left pixels.</param>
    internal sealed class SheetSurround(PngRows rows, IReadOnlyList<SKRectI> slices)
    {
        /// <summary>How far two pixels may differ per channel and still be one colour, as the slicer allows.</summary>
        private const int Agree = 6;

        private readonly (byte R, byte G, byte B)[] _corners = new (byte, byte, byte)[4];
        private readonly List<(byte R, byte G, byte B)> _edge = [];   // the first colour, then up to two that disagree with it
        private bool _edgeSeen;
        private bool _translucent;
        private int _seen;

        public void Take(int y, ReadOnlySpan<byte> row)
        {
            var w = rows.Width;
            if (rows.HasAlpha && !_translucent)
                for (var i = 3; i < w * 4; i += 4)
                    if (row[i] != 255) { _translucent = true; break; }
            if (y == 0) { Corner(0, row, 0); Corner(1, row, w - 1); }
            if (y == rows.Height - 1) { Corner(2, row, 0); Corner(3, row, w - 1); }
            if (!_translucent)
            {
                if (y == 0 || y == rows.Height - 1)
                    for (var x = 0; x < w; x++) Edge(row, x, y);
                else
                {
                    Edge(row, 0, y);
                    Edge(row, w - 1, y);
                }
            }
            _seen = Math.Max(_seen, y + 1);
        }

        private void Corner(int at, ReadOnlySpan<byte> row, int x) => _corners[at] = (row[x * 4], row[x * 4 + 1], row[x * 4 + 2]);

        private void Edge(ReadOnlySpan<byte> row, int x, int y)
        {
            if (_edge.Count >= 3) return;   // already known to disagree, with colours to name
            foreach (var s in slices)
                if (s.Contains(x, y)) return;
            var c = (row[x * 4], row[x * 4 + 1], row[x * 4 + 2]);
            _edgeSeen = true;
            if (_edge.Count == 0 || _edge.TrueForAll(e => !Near(e, c))) _edge.Add(c);
        }

        private static bool Near((byte R, byte G, byte B) a, (byte R, byte G, byte B) b) =>
            Math.Abs(a.R - b.R) <= Agree && Math.Abs(a.G - b.G) <= Agree && Math.Abs(a.B - b.B) <= Agree;

        private static string Hex((byte R, byte G, byte B) c) => $"#{c.R:x2}{c.G:x2}{c.B:x2}";

        /// <summary>
        /// Null for a sheet with real transparency (any pixel not fully opaque),
        /// which is written as drawn; otherwise the colour its edge agrees on.
        /// </summary>
        /// <exception cref="GameWriteBackException">No transparency, and the edge is not one colour.</exception>
        public GameWriteBackBackground? Background(string label)
        {
            if (_seen < rows.Height) throw new InvalidOperationException("the sheet was not read to its last row");
            if (_translucent) return null;
            List<(byte R, byte G, byte B)> found = _edgeSeen ? _edge : [.. _corners.Aggregate(new List<(byte, byte, byte)>(), (l, c) =>
            {
                if (l.Count == 0 || l.TrueForAll(e => !Near(e, c))) l.Add(c);
                return l;
            })];
            if (found.Count > 1)
                throw new MixedBackgroundException($"{label} has no transparency{(rows.HasAlpha ? "" : " (an RGB file, with no alpha channel)")} "
                    + $"and the colours round its edge disagree ({string.Join(", ", found.Select(Hex))}{(found.Count >= 3 ? ", …" : "")}), "
                    + "a checkerboard painted into the pixels, say, so there is no one background colour to lay a redraw on. "
                    + "If it is a checkerboard, the write-back window can make it really transparent; "
                    + "or re-export it with an alpha channel and reopen the clip");
            var bg = found[0];
            return new GameWriteBackBackground(bg.R, bg.G, bg.B, rows.HasAlpha);
        }
    }
}

/// <summary>
/// A sheet with no real transparency whose edge is not one colour: no background
/// to lay a redraw on. The plan lists such sheets in
/// <see cref="GameWriteBackPlan.MixedBackground"/>, where a checkerboard can be offered its cleanup (Q314).
/// </summary>
public sealed class MixedBackgroundException(string message) : GameWriteBackException(message);
