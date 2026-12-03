using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Lightbox.Import.Unity;

/// <summary>One sprite to write, in Unity's own convention.</summary>
/// <param name="Y">Bottom edge measured from the texture's <b>bottom</b>, as Unity stores it.</param>
/// <param name="PivotX">Normalised within the rect, from the left.</param>
/// <param name="PivotY">Normalised within the rect, from the bottom; below zero for a pivot under the rect.</param>
public sealed record UnitySpriteRect(string Name, int X, int Y, int Width, int Height, double PivotX, double PivotY);

/// <summary>A <c>.meta</c> with new slicing, and what happened to the sprites it had.</summary>
/// <param name="Sprites">What was written, in order, each under the name it took.</param>
/// <param name="Kept">Old sprites a new cell covers: they keep their name and ids, so a clip still shows that figure (Q316).</param>
/// <param name="Added">Sprites new to the texture.</param>
/// <param name="Removed">Sprites the texture had and no longer has: a clip that shows one loses that frame.</param>
/// <param name="Loses">Per-sprite data the old sprites had and the new ones do not: borders, outlines, physics shapes, a rig.</param>
/// <param name="WasSprite">The texture was already imported as a sprite; false means its import type changes too.</param>
public sealed record UnityMetaSpriteWrite(
    string Text,
    IReadOnlyList<UnitySpriteRect> Sprites,
    IReadOnlyList<string> Kept,
    IReadOnlyList<string> Added,
    IReadOnlyList<string> Removed,
    IReadOnlyList<string> Loses,
    bool WasSprite);

/// <summary>
/// Writes a texture's sprite slicing into its <c>.meta</c> (Q309).
/// </summary>
/// <remarks>
/// <para>
/// The one Unity file Lightbox writes, and only for this: Q300 said never, and
/// Q309 reversed it for the slicing an artist has confirmed. So the edit is as
/// narrow as it can be. Three things change — <c>spriteMode</c> becomes
/// Multiple, <c>textureType</c> becomes Sprite, and the <c>spriteSheet</c>'s
/// <c>sprites</c> list and <c>nameFileIdTable</c> are replaced. Every other
/// line, the platform settings, compression, the GUID and the line endings,
/// comes back exactly as Unity wrote it.
/// </para>
/// <para>
/// Pure text in, text out. Writing the file, keeping a copy of the old one and
/// proving the result reads back are the caller's, so this can be tested on a
/// string and the file handling stays in one place.
/// </para>
/// </remarks>
public static class UnityTextureMetaWriter
{
    /// <summary>Unity's custom-pivot alignment.</summary>
    public const int CustomAlignment = 9;

    // A name Unity's YAML reads back as the same plain string: no colon-space,
    // no leading indicator, no line break. A file name is untrusted input.
    private static readonly Regex SafeName = new(@"^[A-Za-z0-9_][A-Za-z0-9_ .()\-]*$", RegexOptions.CultureInvariant);

    /// <summary>A name Unity's YAML reads back as the same plain string, which the sprite and clip writers both require.</summary>
    internal static bool IsSafeName(string name) => SafeName.IsMatch(name) && !name.EndsWith(' ');

    /// <param name="label">Names the file in errors.</param>
    /// <param name="assetName">The texture's file name without extension: a Single-mode texture's one sprite.</param>
    /// <param name="sprites">
    /// The new cells, in the order they are written, each with a proposed name.
    /// A cell that covers an old sprite takes that sprite's name and ids
    /// instead (Q316); one that covers none keeps its proposed name unless an
    /// old sprite had it.
    /// </param>
    /// <param name="keepUnmoved">
    /// Growing a sheet (Q315): an old sprite kept at exactly its old rect is
    /// copied as it was, every line — its pivot, border, outline, physics shape,
    /// rig and custom data — rather than written fresh, so nothing an artist set
    /// on it in Unity is lost. Off for slicing, which re-cuts every rect.
    /// </param>
    /// <exception cref="FormatException">
    /// Not a texture's <c>.meta</c>, no sprite sheet block to write into, or a
    /// sprite this cannot write so that it reads back as itself.
    /// </exception>
    public static UnityMetaSpriteWrite WithSprites(string text, string label, string assetName, IReadOnlyList<UnitySpriteRect> sprites,
        bool keepUnmoved = false)
    {
        if (sprites.Count > UnityTextureMetaReader.MaxSprites)
            throw new FormatException($"{label}: more than {UnityTextureMetaReader.MaxSprites} sprites.");
        var proposed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var s in sprites)
        {
            if (!IsSafeName(s.Name))
                throw new FormatException($"{label}: \"{s.Name}\" is not a sprite name Lightbox can write safely.");
            if (!proposed.Add(s.Name)) throw new FormatException($"{label}: two sprites are both named {s.Name}.");
            if (s.Width <= 0 || s.Height <= 0 || s.X < 0 || s.Y < 0 || !double.IsFinite(s.PivotX) || !double.IsFinite(s.PivotY))
                throw new FormatException($"{label}: {s.Name}'s rect or pivot is not one a sprite can have.");
        }

        var root = UnityYaml.Parse(text, label).FirstOrDefault()?.Root
            ?? throw new FormatException($"{label}: empty.");
        var guid = root["guid"]?.Text ?? "";
        var importer = root["TextureImporter"]
            ?? throw new FormatException($"{label}: not a texture (no TextureImporter).");

        // ---- the sprites the texture has now, with the ids clips point at -----------
        // An id is the sprite's own internalID, or — written by an older Unity —
        // the entry for its name in internalIDToNameTable, as the reader takes it.
        var legacy = LegacyIds(importer["internalIDToNameTable"]);
        var old = new List<(string Name, long Id, string SpriteId, int X, int Y, int W, int H, bool OwnId)>();
        var oldLoses = new List<List<string>>();
        var mode = importer["spriteMode"] is { } m && m.TryLong(out var mv) ? mv : 0;
        if (mode == UnityTextureMeta.ModeMultiple && importer.At("spriteSheet.sprites") is { Kind: UnityYamlNode.NodeKind.Sequence } list)
        {
            foreach (var s in list.Items)
            {
                if (s["name"]?.Text is not { Length: > 0 } n || old.Any(o => o.Name == n)) continue;
                var id = s["internalID"] is { } idNode && idNode.TryLong(out var iv) && iv != 0 ? iv : legacy.GetValueOrDefault(n);
                if (id == 0) continue;
                var r = s["rect"];
                int Int(string k) => r?[k] is { } v && v.TryDouble(out var d) ? (int)Math.Round(d) : 0;
                var own = s["internalID"] is { } ownNode && ownNode.TryLong(out var ov) && ov != 0;
                old.Add((n, id, s["spriteID"]?.Text is { Length: 32 } sid ? sid : SpriteId(guid, n), Int("x"), Int("y"), Int("width"), Int("height"), own));
                var lost = new List<string>();
                if (s["border"] is { } b && new[] { "x", "y", "z", "w" }.Any(k => b[k]?.Text is { } t && t != "0")) lost.Add("9-slice borders");
                if (s["outline"] is { Items.Count: > 0 }) lost.Add("custom outlines");
                if (s["physicsShape"] is { Items.Count: > 0 }) lost.Add("physics shapes");
                if (s["bones"] is { Items.Count: > 0 } || s["vertices"] is { Items.Count: > 0 }) lost.Add("a skinning rig");
                if (s["customData"]?.Text is { Length: > 0 }) lost.Add("custom data");
                oldLoses.Add(lost);
            }
        }
        // A Single texture's one sprite is the whole picture; no cell is it.
        var removedSingle = mode == UnityTextureMeta.ModeSingle ? assetName : null;
        var wasSprite = importer["textureType"] is { } tt && tt.TryLong(out var tv) && tv == 8;

        // ---- identity by overlap (Q316) ------------------------------------------------
        // Each new cell takes the old sprite it covers most, one to one, if the
        // two share more than half of the larger: a clip that showed a figure
        // still shows that figure. Largest overlaps are paired first.
        var pairs = new List<(long Overlap, int New, int Old)>();
        for (var i = 0; i < sprites.Count; i++)
        for (var j = 0; j < old.Count; j++)
        {
            var (s, o) = (sprites[i], old[j]);
            long ox = Math.Min(s.X + s.Width, o.X + o.W) - Math.Max(s.X, o.X);
            long oy = Math.Min(s.Y + s.Height, o.Y + o.H) - Math.Max(s.Y, o.Y);
            if (ox <= 0 || oy <= 0) continue;
            var overlap = ox * oy;
            if (overlap * 2 > Math.Max((long)s.Width * s.Height, (long)o.W * o.H)) pairs.Add((overlap, i, j));
        }
        var matchOf = new int[sprites.Count];
        Array.Fill(matchOf, -1);
        var oldTaken = new bool[old.Count];
        foreach (var (_, i, j) in pairs.OrderByDescending(p => p.Overlap).ThenBy(p => p.New).ThenBy(p => p.Old))
        {
            if (matchOf[i] >= 0 || oldTaken[j]) continue;
            (matchOf[i], oldTaken[j]) = (j, true);
        }

        var oldNames = new HashSet<string>(old.Select(o => o.Name), StringComparer.Ordinal);
        if (removedSingle is not null) oldNames.Add(removedSingle);
        var used = new HashSet<string>(Enumerable.Range(0, sprites.Count).Where(i => matchOf[i] >= 0).Select(i => old[matchOf[i]].Name), StringComparer.Ordinal);
        var taken = new HashSet<long>(old.Select(o => o.Id).Concat(legacy.Values)) { UnitySpriteRef.SingleSpriteFileId };
        var written = new List<(UnitySpriteRect Sprite, long Id, string SpriteId, int Copy)>();
        var kept = new List<string>();
        var added = new List<string>();
        var next = 0;
        for (var i = 0; i < sprites.Count; i++)
        {
            var s = sprites[i];
            if (matchOf[i] >= 0)
            {
                var o = old[matchOf[i]];
                // Unmoved, with its own id: copied whole when the caller asks (growth).
                var copy = keepUnmoved && o.OwnId && (s.X, s.Y, s.Width, s.Height) == (o.X, o.Y, o.W, o.H) ? matchOf[i] : -1;
                written.Add((s with { Name = o.Name }, o.Id, o.SpriteId, copy));
                kept.Add(o.Name);
                continue;
            }
            // On a sheet that had sprites, the lowest name no old sprite had, in
            // reading order — so a removed sprite's name never comes back on
            // another drawing. On a fresh sheet, the name proposed.
            var name = s.Name;
            if (old.Count > 0 || removedSingle is not null)
            {
                do name = $"{assetName}_{next++}";
                while (oldNames.Contains(name) || used.Contains(name));
                if (!SafeName.IsMatch(name)) throw new FormatException($"{label}: \"{name}\" is not a sprite name Lightbox can write safely.");
            }
            else if (used.Contains(name)) throw new FormatException($"{label}: two sprites are both named {name}.");
            used.Add(name);
            var id = InternalId(guid, name, taken);
            taken.Add(id);
            written.Add((s with { Name = name }, id, SpriteId(guid, name), -1));
            added.Add(name);
        }
        var copied = written.Where(w => w.Copy >= 0).Select(w => w.Copy).ToHashSet();
        var loses = new SortedSet<string>(oldLoses.Where((_, j) => !copied.Contains(j)).SelectMany(l => l), StringComparer.Ordinal);
        var removed = old.Where((_, j) => !oldTaken[j]).Select(o => o.Name).ToList();
        if (removedSingle is not null) removed.Insert(0, removedSingle);

        // Each line keeps its own ending — split on \n, a Windows line keeps its
        // \r — so a file with both kinds comes back with both and no line
        // outside the slicing changes by a byte. Lines written here take the
        // file's usual ending.
        var cr = text.Contains("\r\n", StringComparison.Ordinal) ? "\r" : "";
        var lines = text.Split('\n').ToList();

        var importerAt = lines.FindIndex(l => Bare(l) == "TextureImporter:");
        if (importerAt < 0) throw new FormatException($"{label}: not a texture (no TextureImporter).");
        Set(lines, importerAt, "  spriteMode: ", "2", label);
        Set(lines, importerAt, "  textureType: ", "8", label);

        // The older id table is retired: every sprite now carries its own id,
        // and a stale entry left behind could name an id no sprite has.
        var legacyAt = lines.FindIndex(importerAt, l => l.StartsWith("  internalIDToNameTable:", StringComparison.Ordinal));
        if (legacyAt >= 0 && Bare(lines[legacyAt]).TrimEnd() == "  internalIDToNameTable:")
        {
            var legacyEnd = SequenceEnd(lines, legacyAt, 2);
            lines.RemoveRange(legacyAt, legacyEnd - legacyAt);
            lines.Insert(legacyAt, "  internalIDToNameTable: []" + cr);
        }

        var sheetAt = lines.FindIndex(importerAt, l => Bare(l) == "  spriteSheet:");
        if (sheetAt < 0) throw new FormatException($"{label}: no spriteSheet block to write the sprites into.");
        var sheetEnd = BlockEnd(lines, sheetAt, 2);
        var spritesAt = lines.FindIndex(sheetAt, sheetEnd - sheetAt, l => l.StartsWith("    sprites:", StringComparison.Ordinal));
        if (spritesAt < 0) throw new FormatException($"{label}: its spriteSheet has no sprites list.");

        // ---- the sprites list --------------------------------------------------------
        var spritesEnd = lines[spritesAt].TrimEnd() == "    sprites:" ? SequenceEnd(lines, spritesAt, 4) : spritesAt + 1;
        var block = new List<string>();
        if (written.Count == 0) block.Add("    sprites: []");
        else
        {
            block.Add("    sprites:");
            var originals = Items(lines, spritesAt, spritesEnd);
            foreach (var (s, id, sid, copy) in written)
                block.AddRange(copy >= 0 && originals.TryGetValue(old[copy].Name, out var asWas) ? asWas : Item(s, id, sid));
        }
        lines.RemoveRange(spritesAt, spritesEnd - spritesAt);
        lines.InsertRange(spritesAt, block.Select(l => l + cr));

        // ---- the name table Unity 2021+ reads the ids from ----------------------------
        sheetEnd = BlockEnd(lines, sheetAt, 2);
        var table = new List<string>();
        if (written.Count == 0) table.Add("    nameFileIdTable: {}");
        else
        {
            table.Add("    nameFileIdTable:");
            foreach (var (s, id, _, _) in written) table.Add($"      {s.Name}: {id.ToString(CultureInfo.InvariantCulture)}");
        }
        var tableAt = lines.FindIndex(sheetAt, sheetEnd - sheetAt, l => l.StartsWith("    nameFileIdTable:", StringComparison.Ordinal));
        if (tableAt >= 0)
        {
            var tableEnd = lines[tableAt].TrimEnd() == "    nameFileIdTable:" ? BlockEnd(lines, tableAt, 4) : tableAt + 1;
            lines.RemoveRange(tableAt, tableEnd - tableAt);
            lines.InsertRange(tableAt, table.Select(l => l + cr));
        }
        else lines.InsertRange(sheetEnd, table.Select(l => l + cr));

        return new UnityMetaSpriteWrite(string.Join('\n', lines), written.Select(w => w.Sprite).ToList(), kept, added, removed, loses.ToList(), wasSprite);
    }

    private static IEnumerable<string> Item(UnitySpriteRect s, long id, string spriteId)
    {
        string I(int v) => v.ToString(CultureInfo.InvariantCulture);
        string F(double v) => (v == 0 ? 0 : v).ToString("R", CultureInfo.InvariantCulture);
        yield return "    - serializedVersion: 2";
        yield return $"      name: {s.Name}";
        yield return "      rect:";
        yield return "        serializedVersion: 2";
        yield return $"        x: {I(s.X)}";
        yield return $"        y: {I(s.Y)}";
        yield return $"        width: {I(s.Width)}";
        yield return $"        height: {I(s.Height)}";
        yield return $"      alignment: {CustomAlignment}";
        yield return $"      pivot: {{x: {F(s.PivotX)}, y: {F(s.PivotY)}}}";
        yield return "      border: {x: 0, y: 0, z: 0, w: 0}";
        yield return "      customData: ";
        yield return "      outline: []";
        yield return "      physicsShape: []";
        yield return "      tessellationDetail: 0";
        yield return "      bones: []";
        yield return $"      spriteID: {spriteId}";
        yield return $"      internalID: {id.ToString(CultureInfo.InvariantCulture)}";
        yield return "      vertices: []";
        yield return "      indices: ";
        yield return "      edges: []";
        yield return "      weights: []";
    }

    /// <summary>
    /// Each sprite's item in a <c>.meta</c>'s sprite list, as text, by name:
    /// what a grown sheet must carry through unchanged.
    /// </summary>
    public static IReadOnlyDictionary<string, string> SpriteItems(string text)
    {
        var lines = text.Split('\n').ToList();
        var sheetAt = lines.FindIndex(l => Bare(l) == "  spriteSheet:");
        if (sheetAt < 0) return new Dictionary<string, string>();
        var spritesAt = lines.FindIndex(sheetAt, l => Bare(l).TrimEnd() == "    sprites:");
        if (spritesAt < 0) return new Dictionary<string, string>();
        return Items(lines, spritesAt, SequenceEnd(lines, spritesAt, 4)).ToDictionary(kv => kv.Key, kv => string.Join('\n', kv.Value), StringComparer.Ordinal);
    }

    /// <summary>
    /// Each sprite item in the list as it stands, its lines without their
    /// endings, by name — what <c>keepUnmoved</c> copies.
    /// </summary>
    private static Dictionary<string, List<string>> Items(List<string> lines, int spritesAt, int spritesEnd)
    {
        var items = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        List<string>? current = null;
        for (var i = spritesAt + 1; i < spritesEnd; i++)
        {
            var l = Bare(lines[i]);
            if (l.StartsWith("    - ", StringComparison.Ordinal)) current = [];
            if (current is null) continue;
            current.Add(l);
            if (l.StartsWith("      name: ", StringComparison.Ordinal)) items.TryAdd(l["      name: ".Length..].Trim(), current);
        }
        return items;
    }

    /// <summary>Replace a scalar key directly under the importer; refuse a meta without it.</summary>
    private static void Set(List<string> lines, int importerAt, string prefix, string value, string label)
    {
        var end = BlockEnd(lines, importerAt, 0);
        var at = lines.FindIndex(importerAt, end - importerAt, l => l.StartsWith(prefix, StringComparison.Ordinal));
        if (at < 0) throw new FormatException($"{label}: no {prefix.Trim().TrimEnd(':')} to set.");
        lines[at] = prefix + value + (lines[at].EndsWith('\r') ? "\r" : "");
    }

    /// <summary>The first line after <paramref name="at"/> indented no deeper than <paramref name="indent"/>.</summary>
    private static int BlockEnd(List<string> lines, int at, int indent)
    {
        for (var i = at + 1; i < lines.Count; i++)
        {
            if (Bare(lines[i]).Length == 0) continue;
            if (Indent(lines[i]) <= indent) return i;
        }
        return Bare(lines[^1]).Length == 0 ? lines.Count - 1 : lines.Count;
    }

    /// <summary>A line without the carriage return a Windows ending leaves on it.</summary>
    private static string Bare(string line) => line.EndsWith('\r') ? line[..^1] : line;

    /// <summary>A block sequence whose dashes may sit at the key's own indent, as Unity writes them.</summary>
    private static int SequenceEnd(List<string> lines, int at, int indent)
    {
        for (var i = at + 1; i < lines.Count; i++)
        {
            if (Bare(lines[i]).Length == 0) continue;
            var d = Indent(lines[i]);
            if (d > indent || (d == indent && lines[i].AsSpan(d).StartsWith("- "))) continue;
            return i;
        }
        return Bare(lines[^1]).Length == 0 ? lines.Count - 1 : lines.Count;
    }

    private static int Indent(string line)
    {
        var n = 0;
        while (n < line.Length && line[n] == ' ') n++;
        return n;
    }

    // Older importers keep ids in a table: - first: {213: id} second: name
    private static Dictionary<string, long> LegacyIds(UnityYamlNode? table)
    {
        var ids = new Dictionary<string, long>(StringComparer.Ordinal);
        if (table is not { Kind: UnityYamlNode.NodeKind.Sequence }) return ids;
        foreach (var e in table.Items)
            if (e["second"]?.Text is { } name && e["first"]?["213"] is { } idNode && idNode.TryLong(out var id) && id != 0)
                ids.TryAdd(name, id);
        return ids;
    }

    /// <summary>
    /// A new sprite's id: from the texture and the name, so the same slicing
    /// writes the same file. A non-zero 32-bit number, the form Unity 6 mints
    /// its own sprites' ids in (Q315); an id an old sprite has is never reused.
    /// </summary>
    private static long InternalId(string guid, string name, HashSet<long> taken)
    {
        for (var salt = 0; ; salt++)
        {
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{guid}/{name}/{salt}"));
            long id = BitConverter.ToInt32(hash, 0);
            if (id != 0 && id != int.MinValue && !taken.Contains(id)) return id;
        }
    }

    private static string SpriteId(string guid, string name) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{guid}/{name}/sprite")).AsSpan(0, 16));
}
