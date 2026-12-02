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
/// <param name="Kept">Sprites that were there by name, and keep their ids so clips still find them.</param>
/// <param name="Added">Sprites new to the texture.</param>
/// <param name="Removed">Sprites the texture had and no longer has: a clip that shows one loses that frame.</param>
public sealed record UnityMetaSpriteWrite(string Text, IReadOnlyList<string> Kept, IReadOnlyList<string> Added, IReadOnlyList<string> Removed);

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

    /// <param name="label">Names the file in errors.</param>
    /// <exception cref="FormatException">
    /// Not a texture's <c>.meta</c>, no sprite sheet block to write into, or a
    /// sprite this cannot write so that it reads back as itself.
    /// </exception>
    public static UnityMetaSpriteWrite WithSprites(string text, string label, IReadOnlyList<UnitySpriteRect> sprites)
    {
        if (sprites.Count > UnityTextureMetaReader.MaxSprites)
            throw new FormatException($"{label}: more than {UnityTextureMetaReader.MaxSprites} sprites.");
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var s in sprites)
        {
            if (!SafeName.IsMatch(s.Name) || s.Name.EndsWith(' '))
                throw new FormatException($"{label}: \"{s.Name}\" is not a sprite name Lightbox can write safely.");
            if (!names.Add(s.Name)) throw new FormatException($"{label}: two sprites are both named {s.Name}.");
            if (s.Width <= 0 || s.Height <= 0 || s.X < 0 || s.Y < 0 || !double.IsFinite(s.PivotX) || !double.IsFinite(s.PivotY))
                throw new FormatException($"{label}: {s.Name}'s rect or pivot is not one a sprite can have.");
        }

        var root = UnityYaml.Parse(text, label).FirstOrDefault()?.Root
            ?? throw new FormatException($"{label}: empty.");
        var guid = root["guid"]?.Text ?? "";
        var importer = root["TextureImporter"]
            ?? throw new FormatException($"{label}: not a texture (no TextureImporter).");
        var existing = new Dictionary<string, (long Id, string SpriteId)>(StringComparer.Ordinal);
        if (importer.At("spriteSheet.sprites") is { Kind: UnityYamlNode.NodeKind.Sequence } old)
            foreach (var s in old.Items)
                if (s["name"]?.Text is { Length: > 0 } n && s["internalID"] is { } idNode && idNode.TryLong(out var id) && id != 0)
                    existing.TryAdd(n, (id, s["spriteID"]?.Text is { Length: 32 } sid ? sid : SpriteId(guid, n)));

        var newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').ToList();

        var importerAt = lines.FindIndex(l => l == "TextureImporter:");
        if (importerAt < 0) throw new FormatException($"{label}: not a texture (no TextureImporter).");
        Set(lines, importerAt, "  spriteMode: ", "2", label);
        Set(lines, importerAt, "  textureType: ", "8", label);

        var sheetAt = lines.FindIndex(importerAt, l => l == "  spriteSheet:");
        if (sheetAt < 0) throw new FormatException($"{label}: no spriteSheet block to write the sprites into.");
        var sheetEnd = BlockEnd(lines, sheetAt, 2);
        var spritesAt = lines.FindIndex(sheetAt, sheetEnd - sheetAt, l => l.StartsWith("    sprites:", StringComparison.Ordinal));
        if (spritesAt < 0) throw new FormatException($"{label}: its spriteSheet has no sprites list.");

        // ---- ids: kept by name, else made from the texture and the name -----------
        var taken = new HashSet<long>(existing.Values.Select(v => v.Id));
        var written = new List<(UnitySpriteRect Sprite, long Id, string SpriteId)>();
        var kept = new List<string>();
        var added = new List<string>();
        foreach (var s in sprites)
        {
            if (existing.TryGetValue(s.Name, out var was))
            {
                written.Add((s, was.Id, was.SpriteId));
                kept.Add(s.Name);
                continue;
            }
            var id = InternalId(guid, s.Name, taken);
            taken.Add(id);
            written.Add((s, id, SpriteId(guid, s.Name)));
            added.Add(s.Name);
        }
        var removed = existing.Keys.Where(n => !names.Contains(n)).ToList();

        // ---- the sprites list --------------------------------------------------------
        var spritesEnd = lines[spritesAt].TrimEnd() == "    sprites:" ? SequenceEnd(lines, spritesAt, 4) : spritesAt + 1;
        var block = new List<string>();
        if (written.Count == 0) block.Add("    sprites: []");
        else
        {
            block.Add("    sprites:");
            foreach (var (s, id, sid) in written) block.AddRange(Item(s, id, sid));
        }
        lines.RemoveRange(spritesAt, spritesEnd - spritesAt);
        lines.InsertRange(spritesAt, block);

        // ---- the name table Unity 2021+ reads the ids from ----------------------------
        sheetEnd = BlockEnd(lines, sheetAt, 2);
        var table = new List<string>();
        if (written.Count == 0) table.Add("    nameFileIdTable: {}");
        else
        {
            table.Add("    nameFileIdTable:");
            foreach (var (s, id, _) in written) table.Add($"      {s.Name}: {id.ToString(CultureInfo.InvariantCulture)}");
        }
        var tableAt = lines.FindIndex(sheetAt, sheetEnd - sheetAt, l => l.StartsWith("    nameFileIdTable:", StringComparison.Ordinal));
        if (tableAt >= 0)
        {
            var tableEnd = lines[tableAt].TrimEnd() == "    nameFileIdTable:" ? BlockEnd(lines, tableAt, 4) : tableAt + 1;
            lines.RemoveRange(tableAt, tableEnd - tableAt);
            lines.InsertRange(tableAt, table);
        }
        else lines.InsertRange(sheetEnd, table);

        return new UnityMetaSpriteWrite(string.Join(newline, lines), kept, added, removed);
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

    /// <summary>Replace a scalar key directly under the importer; refuse a meta without it.</summary>
    private static void Set(List<string> lines, int importerAt, string prefix, string value, string label)
    {
        var end = BlockEnd(lines, importerAt, 0);
        var at = lines.FindIndex(importerAt, end - importerAt, l => l.StartsWith(prefix, StringComparison.Ordinal));
        if (at < 0) throw new FormatException($"{label}: no {prefix.Trim().TrimEnd(':')} to set.");
        lines[at] = prefix + value;
    }

    /// <summary>The first line after <paramref name="at"/> indented no deeper than <paramref name="indent"/>.</summary>
    private static int BlockEnd(List<string> lines, int at, int indent)
    {
        for (var i = at + 1; i < lines.Count; i++)
        {
            if (lines[i].Length == 0) continue;
            if (Indent(lines[i]) <= indent) return i;
        }
        return lines[^1].Length == 0 ? lines.Count - 1 : lines.Count;
    }

    /// <summary>A block sequence whose dashes may sit at the key's own indent, as Unity writes them.</summary>
    private static int SequenceEnd(List<string> lines, int at, int indent)
    {
        for (var i = at + 1; i < lines.Count; i++)
        {
            if (lines[i].Length == 0) continue;
            var d = Indent(lines[i]);
            if (d > indent || (d == indent && lines[i].AsSpan(d).StartsWith("- "))) continue;
            return i;
        }
        return lines[^1].Length == 0 ? lines.Count - 1 : lines.Count;
    }

    private static int Indent(string line)
    {
        var n = 0;
        while (n < line.Length && line[n] == ' ') n++;
        return n;
    }

    /// <summary>
    /// A new sprite's id: from the texture and the name, so the same slicing
    /// writes the same file. Unity accepts any id the name table gives it.
    /// </summary>
    private static long InternalId(string guid, string name, HashSet<long> taken)
    {
        for (var salt = 0; ; salt++)
        {
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{guid}/{name}/{salt}"));
            var id = BitConverter.ToInt64(hash, 0);
            if (id != 0 && id != long.MinValue && !taken.Contains(id)) return id;
        }
    }

    private static string SpriteId(string guid, string name) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{guid}/{name}/sprite")).AsSpan(0, 16));
}
