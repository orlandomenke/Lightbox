using System.Globalization;

namespace Lightbox.Import.Unity;

/// <summary>A clip's text after a rewrite, and whether anything changed.</summary>
public sealed record UnityAnimEdit(string Text, bool Changed);

/// <summary>
/// Rewrites a sprite-swap clip's sprite keys and nothing else (Q311 stage 1,
/// docs/DESIGN-unity-link.md "Writing timing back"). Kept apart from write-back
/// so adding keys for new frames (Q315) reuses it.
/// </summary>
/// <remarks>
/// <para>
/// <b>A splice, not a serializer.</b> The file is edited as lines: the sprite
/// curve's key list, the binding constant's <c>pptrCurveMapping</c> (one entry
/// per key, in key order — it describes the keys) and, only when the clip's
/// length changed, <c>m_StopTime</c>. Every other line, its spelling and its
/// line ending are copied as they were, which is the only way to promise that
/// curves, events and settings Lightbox does not model survive.
/// </para>
/// <para>
/// <b>Unchanged is untouched.</b> When the exposures given are the ones the file
/// already reads as — on the clip's own frame grid, through
/// <see cref="UnityClipTiming"/> — the text comes back as it went in.
/// </para>
/// <para>
/// <b>Narrow on purpose.</b> One <c>m_Sprite</c> curve and no other object
/// curve: with two renderers the clip's length is shared, and with any other
/// object curve the mapping is shared, so neither can be shown safe to rewrite.
/// Both are refusals naming the reason. The format is learned from Unity's
/// manual and from text Unity wrote in the owner's own projects (L1).
/// </para>
/// </remarks>
public static class UnityAnimWriter
{
    /// <summary>
    /// <paramref name="text"/> with its one sprite track keyed by
    /// <paramref name="exposures"/>: a key where each starts, the clip stopping
    /// where the last one ends. A null sprite is a blank key.
    /// </summary>
    /// <exception cref="ArgumentException">The exposures are empty, have a zero length or leave a gap.</exception>
    /// <exception cref="FormatException">The clip is not one this can rewrite, naming why and <paramref name="label"/>.</exception>
    public static UnityAnimEdit WithSpriteKeys(string text, string label, IReadOnlyList<UnityExposure> exposures)
    {
        if (exposures.Count == 0) throw new ArgumentException("a clip needs at least one key", nameof(exposures));
        if (exposures[0].Start < 0) throw new ArgumentException("a key before the clip starts", nameof(exposures));
        for (var i = 0; i < exposures.Count; i++)
        {
            if (exposures[i].Length < 1) throw new ArgumentException($"exposure {i + 1} has no length", nameof(exposures));
            if (i > 0 && exposures[i].Start != exposures[i - 1].Start + exposures[i - 1].Length)
                throw new ArgumentException($"exposure {i + 1} does not start where exposure {i} ends", nameof(exposures));
        }

        var clip = UnityAnimReader.Read(text, label);
        if (clip.Tracks.Count != 1)
            throw new FormatException($"{label}: the clip drives {clip.Tracks.Count} sprite renderers, which share its length; only a clip with one renderer has its timing written.");
        var curves = UnityYaml.Parse(text, label)
            .Select(d => d.Root["AnimationClip"]).OfType<UnityYamlNode>()
            .SelectMany(c => c["m_PPtrCurves"]?.Items ?? []).ToList();
        var other = curves.Select(c => c["attribute"]?.Text ?? "").FirstOrDefault(a => a != "m_Sprite");
        if (other is not null)
            throw new FormatException($"{label}: the clip also animates '{other}', which shares the sprite keys' object list; its timing is not written.");
        // Every key is written back as a texture's sprite (type 3); a reference
        // of another kind would change meaning, and the reader cannot see it.
        var kind = curves.SelectMany(c => c["curve"]?.Items ?? []).Select(k => k["value"])
            .Where(v => v?["fileID"]?.Text is not (null or "" or "0"))
            .Select(v => v?["type"]?.Text ?? "").FirstOrDefault(t => t != "3");
        if (kind is not null)
            throw new FormatException($"{label}: a sprite key references an object of type {(kind.Length == 0 ? "(none)" : kind)}, not a texture's sprite; its timing is not written.");

        var track = clip.Tracks[0];
        var rate = clip.SampleRate;
        var now = UnityClipTiming.Exposures(track, rate, clip.StopTime).Exposures;
        if (now.SequenceEqual(exposures)) return new UnityAnimEdit(text, false);

        var lines = text.Split('\n');
        var edits = new List<(int From, int Count, List<string> With)>();

        // ---- the sprite curve's keys -----------------------------------------------
        var header = Unique(lines, "m_PPtrCurves:", label);
        if (Bare(lines[header]).Trim() != "m_PPtrCurves:")
            throw new FormatException($"{label}: no m_PPtrCurves laid out as Unity writes it.");
        var itemIndent = Indent(lines[header]);
        var item = header + 1;
        if (item >= lines.Length || !IsItem(lines[item], itemIndent))
            throw new FormatException($"{label}: m_PPtrCurves is not laid out as Unity writes it.");
        var keyIndent = itemIndent + 2;
        var curve = -1;
        for (var i = item; i < lines.Length; i++)
        {
            var l = Bare(lines[i]);
            if (i > item && Indent(l) <= itemIndent && l.Trim().Length > 0) break;
            var content = i == item ? l[(itemIndent + 2)..] : (Indent(l) == keyIndent ? l[keyIndent..] : null);
            if (content is "curve:") { curve = i; break; }
        }
        if (curve < 0) throw new FormatException($"{label}: the sprite curve has no key list laid out as Unity writes it.");

        var first = curve + 1;
        var end = first;
        while (end < lines.Length)
        {
            var l = Bare(lines[end]);
            var ind = Indent(l);
            if (ind > keyIndent || (ind == keyIndent && l[ind..].StartsWith("- ", StringComparison.Ordinal))) end++;
            else break;
        }
        if ((end - first) % 2 != 0 || end == first)
            throw new FormatException($"{label}: the sprite keys are not in the shape Unity writes (a time and a value each).");
        var dash = "";
        var valueIndent = 0;
        for (var i = first; i < end; i += 2)
        {
            var t = Bare(lines[i]);
            var v = Bare(lines[i + 1]);
            var at = t.IndexOf("- time:", StringComparison.Ordinal);
            if (at != keyIndent || !v.TrimStart().StartsWith("value:", StringComparison.Ordinal) || Indent(v) != keyIndent + 2)
                throw new FormatException($"{label}: the sprite keys are not in the shape Unity writes (a time and a value each).");
            dash = t[..(at + 2)];
            valueIndent = Indent(v);
        }
        var cr = lines[first].EndsWith('\r') ? "\r" : "";
        var keys = new List<string>(exposures.Count * 2);
        foreach (var e in exposures)
        {
            keys.Add($"{dash}time: {Time(e.Start / rate)}{cr}");
            keys.Add($"{new string(' ', valueIndent)}value: {Ref(e.Sprite)}{cr}");
        }
        edits.Add((first, end - first, keys));

        // ---- the binding constant's object list, when there is one -----------------
        var mapping = Unique(lines, "pptrCurveMapping:", label, optional: true);
        if (mapping >= 0)
        {
            var ml = Bare(lines[mapping]);
            var mIndent = Indent(ml);
            var mcr = lines[mapping].EndsWith('\r') ? "\r" : "";
            var rest = ml[(mIndent + "pptrCurveMapping:".Length)..].Trim();
            var entries = exposures.Select(e => $"{new string(' ', mIndent)}- {Ref(e.Sprite)}{mcr}").ToList();
            if (rest == "[]")
                edits.Add((mapping, 1, [$"{new string(' ', mIndent)}pptrCurveMapping:{mcr}", .. entries]));
            else if (rest.Length == 0)
            {
                var m = mapping + 1;
                while (m < lines.Length && IsItem(lines[m], mIndent))
                {
                    if (!Bare(lines[m]).TrimEnd().EndsWith('}'))
                        throw new FormatException($"{label}: pptrCurveMapping is not laid out as Unity writes it.");
                    m++;
                }
                if (m < lines.Length && Indent(Bare(lines[m])) > mIndent && Bare(lines[m]).Trim().Length > 0)
                    throw new FormatException($"{label}: pptrCurveMapping is not laid out as Unity writes it.");
                edits.Add((mapping + 1, m - mapping - 1, entries));
            }
            else throw new FormatException($"{label}: pptrCurveMapping is not laid out as Unity writes it.");
        }

        // ---- the stop time, only when the clip's length changed ---------------------
        var stopFrame = (int)Math.Round(clip.StopTime * rate, MidpointRounding.AwayFromZero);
        var newEnd = exposures[^1].Start + exposures[^1].Length;
        if (newEnd != stopFrame)
        {
            var stop = Unique(lines, "m_StopTime:", label, optional: true);
            if (stop < 0) throw new FormatException($"{label}: the clip has no m_StopTime to lengthen or shorten.");
            var sl = Bare(lines[stop]);
            var scr = lines[stop].EndsWith('\r') ? "\r" : "";
            edits.Add((stop, 1, [$"{sl[..Indent(sl)]}m_StopTime: {Time(newEnd / rate)}{scr}"]));
        }

        // Bottom up, so each splice leaves the earlier ones' line numbers alone.
        var result = lines.ToList();
        foreach (var (from, count, with) in edits.OrderByDescending(e => e.From))
        {
            result.RemoveRange(from, count);
            result.InsertRange(from, with);
        }
        var written = string.Join('\n', result);

        // The reader is the judge: what it reads back is what was asked for.
        var back = UnityAnimReader.Read(written, label);
        var got = UnityClipTiming.Exposures(back.Tracks.Single(), back.SampleRate, back.StopTime).Exposures;
        if (!got.SequenceEqual(exposures))
            throw new FormatException($"{label}: the rewritten clip does not read back as the timing asked for; nothing is written.");
        return new UnityAnimEdit(written, true);
    }

    /// <summary>A time as Unity spells it: the shortest text that round-trips the float it stores.</summary>
    public static string Time(double seconds) => ((float)seconds).ToString("R", CultureInfo.InvariantCulture);

    /// <summary>A sprite reference as Unity writes it; Unity's own "no sprite" for null.</summary>
    public static string Ref(UnitySpriteRef? sprite) => sprite is { } s
        ? $"{{fileID: {s.FileId.ToString(CultureInfo.InvariantCulture)}, guid: {s.Guid}, type: 3}}"
        : "{fileID: 0}";

    private static string Bare(string line) => line.EndsWith('\r') ? line[..^1] : line;

    private static int Indent(string line)
    {
        var n = 0;
        while (n < line.Length && line[n] == ' ') n++;
        return n;
    }

    private static bool IsItem(string line, int indent)
    {
        var l = Bare(line);
        return Indent(l) == indent && l.Length > indent + 1 && l[indent] == '-' && l[indent + 1] == ' ';
    }

    /// <summary>
    /// The one line starting with <paramref name="key"/>, anywhere in the file;
    /// a second is a refusal, so a look-alike line elsewhere is never the one
    /// spliced. -1 when absent and <paramref name="optional"/>.
    /// </summary>
    private static int Unique(string[] lines, string key, string label, bool optional = false)
    {
        var found = -1;
        for (var i = 0; i < lines.Length; i++)
        {
            if (!Bare(lines[i]).TrimStart().StartsWith(key, StringComparison.Ordinal)) continue;
            if (found >= 0) throw new FormatException($"{label}: {key.TrimEnd(':')} appears twice; the clip is not rewritten.");
            found = i;
        }
        return found >= 0 || optional ? found : throw new FormatException($"{label}: no {key} laid out as Unity writes it.");
    }
}
