using System.Security.Cryptography;
using System.Text;
using Lightbox.Core.Documents;
using Lightbox.Import.Unity;

namespace Lightbox.App.Services;

/// <remarks>
/// <para>
/// <b>Timing (Q311 stage 1).</b> The drawing layer's holds and order become the
/// clip's sprite keys — existing sprites only. Each exposure's record names the
/// drawing made for it (<see cref="GameSourceFrame.Drawing"/>), so a re-time or a
/// cel drag is followed by id, never by frame number.
/// </para>
/// <para>
/// <b>Three-way.</b> The record is the timing as opened, the file is Unity's
/// now, the drawing layer is the artist's now. Changed here only: written.
/// Changed in Unity only: kept, and said. Changed in both, differently: stale,
/// and the whole write stops. docs/DESIGN-unity-link.md "Writing timing back".
/// </para>
/// </remarks>
public static partial class GameLinkWriteBack
{
    /// <summary>One exposure on the drawing layer as it is now, and the record its drawing was made for, if any.</summary>
    private sealed record Shown(int Start, int Length, Frame Drawing, GameSourceFrame? Record);

    /// <summary>
    /// The drawing layer's exposures over the document's length: a drawing
    /// starts one, holds continue it, the document's end closes the last.
    /// </summary>
    private static List<Shown> ShownOn(Layer layer, int frameCount, GameSourceTrack track)
    {
        var byId = new Dictionary<string, GameSourceFrame>(StringComparer.Ordinal);
        foreach (var f in track.Frames)
            // A grown sheet's drawing can have a blank key's record and, once its
            // sprite landed unkeyed, a sprite's (Q315): the sprite is what it is now.
            if (f.Drawing is { } id && (!byId.TryGetValue(id, out var had) || (had.Texture is null && f.Texture is not null)))
                byId[id] = f;
        var shown = new List<Shown>();
        for (var k = 0; k < frameCount; k++)
        {
            if ((k < layer.Cels.Count ? layer.Cels[k].Frame : null) is not { } drawing) continue;
            if (shown.Count > 0) shown[^1] = shown[^1] with { Length = k - shown[^1].Start };
            shown.Add(new Shown(k, frameCount - k, drawing, byId.GetValueOrDefault(drawing.Id)));
        }
        return shown;
    }

    /// <summary>True when every exposure's record names its drawing: a clip opened since timing write-back.</summary>
    private static bool Tracked(GameSourceTrack track) => track.Frames.Count > 0 && track.Frames.All(f => f.Drawing is not null);

    private static bool Blank(Frame f) => !f.HasBaseline && f.Strokes.Count == 0;

    private static UnitySpriteRef? RefOf(GameSourceFrame f) =>
        f.Texture is null ? null : new UnitySpriteRef(f.Texture.ToLowerInvariant(), f.Sprite);

    /// <summary>
    /// What happens to the clip's timing: the change, the rewrite when there is
    /// one, and any note worth making either way.
    /// </summary>
    private static (GameTimingChange Timing, GameClipEdit? Edit) PlanTiming(Doc doc, GameSource source, GameSourceTrack drawn, Layer layer,
        UnityProjectIndex index, List<string> notes)
    {
        var baseline = drawn.Frames.OrderBy(f => f.Start).Select(f => new UnityExposure(f.Start, f.Length, RefOf(f))).ToList();
        var names = new Dictionary<UnitySpriteRef, string>();
        foreach (var f in drawn.Frames)
            if (RefOf(f) is { } r && f.Name is { } n) names.TryAdd(r, n);
        string Name(UnitySpriteRef? r) => r is not { } s ? "a blank key" : names.GetValueOrDefault(s) ?? $"sprite {s.FileId}";
        List<GameTimingExposure> Named(IEnumerable<UnityExposure> e) => e.Select(x => new GameTimingExposure(x.Start, x.Length, x.Sprite is null ? null : Name(x.Sprite))).ToList();

        var shown = ShownOn(layer, doc.Scene.FrameCount, drawn);
        GameTimingChange Not(string why) => new(GameTimingStatus.NotWritten, why, source.Clip, [], Named(baseline), Named(baseline));

        // ---- ours: the drawing layer, as sprite keys -----------------------------------
        if (!Tracked(drawn))
        {
            // Holds unchanged is all that can be told without ids; a swap cannot be seen.
            var same = shown.Select(s => (s.Start, s.Length)).SequenceEqual(baseline.Select(b => (b.Start, b.Length)));
            return (same ? GameTimingChange.None with { Clip = source.Clip, Before = Named(baseline), After = Named(baseline) }
                : Not("this clip was opened before Lightbox could write timing back; reopen the clip to write its timing"), null);
        }
        var firstMapped = shown.FindIndex(s => s.Record is not null);
        var lastMapped = shown.FindLastIndex(s => s.Record is not null);
        if (firstMapped < 0) return (Not("the drawing layer shows none of the clip's sprites, so there is no timing to write"), null);
        for (var i = 0; i < shown.Count; i++)
        {
            var s = shown[i];
            if (s.Record is not null) continue;
            // An empty drawing before the first sprite or after the last is where
            // the clip starts late or stops — what opening put there — not a frame.
            if ((i < firstMapped || i > lastMapped) && Blank(s.Drawing)) continue;
            return (Not($"not written — the clip has no sprite for it: frame {s.Start + 1} is a new drawing. New frames come later, so the clip's timing is left as it is"), null);
        }
        var mapped = shown.Skip(firstMapped).Take(lastMapped - firstMapped + 1).ToList();
        var ours = mapped.Select(s => new UnityExposure(s.Start, s.Length, RefOf(s.Record!))).ToList();
        return ClipTiming(source, drawn, baseline, ours, mapped.Select(s => (s.Drawing.Id, s.Start, s.Length)).ToList(), index, notes, Name);
    }

    /// <summary>
    /// The three-way half of planning a clip's timing, shared with a grown
    /// sheet's (Q315): <paramref name="ours"/> against the record's
    /// <paramref name="baseline"/> and the file as it is now.
    /// </summary>
    /// <param name="frames">Per key in <paramref name="ours"/>, the drawing shown: what the record becomes once the clip lands.</param>
    private static (GameTimingChange Timing, GameClipEdit? Edit) ClipTiming(GameSource source, GameSourceTrack drawn,
        List<UnityExposure> baseline, List<UnityExposure> ours, List<(string Drawing, int Start, int Length)> frames,
        UnityProjectIndex index, List<string> notes, Func<UnitySpriteRef?, string> Name)
    {
        List<GameTimingExposure> Named(IEnumerable<UnityExposure> e) => e.Select(x => new GameTimingExposure(x.Start, x.Length, x.Sprite is null ? null : Name(x.Sprite))).ToList();
        GameTimingChange Not(string why) => new(GameTimingStatus.NotWritten, why, source.Clip, [], Named(baseline), Named(baseline));

        // ---- theirs: the file, now -------------------------------------------------------
        byte[] bytes;
        string text;
        List<UnityExposure> theirs;
        IReadOnlyList<string> moved;
        try
        {
            (bytes, text) = ReadClip(index, source.Clip);
            var clip = UnityAnimReader.Read(text, source.Clip);
            var track = clip.Tracks.FirstOrDefault(t => t.Path == drawn.Path && t.ClassId == drawn.ClassId)
                ?? throw new FormatException($"{source.Clip}: the clip no longer has the sprite curve the document was opened from.");
            var sheet = UnityClipTiming.Exposures(track, clip.SampleRate, clip.StopTime);
            theirs = sheet.Exposures.ToList();
            moved = sheet.Notes;
        }
        catch (Exception e) when (e is FormatException or IOException or UnauthorizedAccessException or GameWriteBackException)
        {
            if (ours.SequenceEqual(baseline)) return (GameTimingChange.None with { Clip = source.Clip, Before = Named(baseline), After = Named(baseline) }, null);
            return (Not($"the clip cannot be read to rewrite its timing: {e.Message}"), null);
        }

        var before = Named(theirs);
        var after = Named(ours);
        if (ours.SequenceEqual(baseline))
        {
            if (!theirs.SequenceEqual(baseline))
                notes.Add($"the clip's timing was changed in Unity since it was opened; Unity's timing is kept");
            return (new GameTimingChange(GameTimingStatus.Unchanged, null, source.Clip, [], before, before), null);
        }
        // A key off the frame grid, or two on one frame, was rounded when the
        // clip opened; a rewrite makes that permanent, so the preview says so.
        var changes = Changes(theirs, ours, Name).Concat(moved.Select(m => $"rewriting the clip settles the game's {m}")).ToList();
        if (ours.SequenceEqual(theirs))
            return (new GameTimingChange(GameTimingStatus.Unchanged, "the game already has this timing", source.Clip, [], before, after), null);
        if (!theirs.SequenceEqual(baseline))
            return (new GameTimingChange(GameTimingStatus.Stale,
                "the clip's timing was changed in Unity since it was opened, and differently here; writing would overwrite that change. Reopen the clip to start from Unity's timing",
                source.Clip, changes, before, after), null);

        UnityAnimEdit edit;
        try
        {
            edit = UnityAnimWriter.WithSpriteKeys(text, source.Clip, ours);
        }
        catch (Exception e) when (e is FormatException or ArgumentException)
        {
            return (new GameTimingChange(GameTimingStatus.NotWritten, e.Message, source.Clip, changes, before, after), null);
        }
        if (!edit.Changed) return (new GameTimingChange(GameTimingStatus.Unchanged, null, source.Clip, [], before, after), null);

        var clipLength = ours[^1].Start + ours[^1].Length;
        var pastEnd = EventTimes(text).Where(t => t * RateOf(text) > clipLength + 1e-3).ToList();
        foreach (var t in pastEnd)
            notes.Add(FormattableString.Invariant($"an event at {t:0.###}s is past the clip's new end; Unity keeps it, and it never fires"));
        return (new GameTimingChange(GameTimingStatus.Ready, null, source.Clip, changes, before, after) { EventsPastEnd = pastEnd },

            new GameClipEdit(source.Clip, Convert.ToHexStringLower(SHA256.HashData(bytes)), edit.Text, ours, frames));
    }

    /// <summary>One sentence per difference, in the artist's terms.</summary>
    private static List<string> Changes(List<UnityExposure> before, List<UnityExposure> after, Func<UnitySpriteRef?, string> name)
    {
        static string Frames(int n) => n == 1 ? "1 frame" : $"{n} frames";
        var lines = new List<string>();
        for (var i = 0; i < Math.Min(before.Count, after.Count); i++)
        {
            var (b, a) = (before[i], after[i]);
            if (a.Sprite == b.Sprite)
            {
                if (a.Length != b.Length) lines.Add($"{name(a.Sprite)} holds {Frames(a.Length)} instead of {b.Length}");
            }
            else
                lines.Add($"exposure {i + 1} shows {name(a.Sprite)} instead of {name(b.Sprite)}"
                    + (a.Length != b.Length ? $", for {Frames(a.Length)} instead of {b.Length}" : ""));
        }
        foreach (var a in after.Skip(before.Count)) lines.Add($"{name(a.Sprite)} is shown again from frame {a.Start + 1}");
        foreach (var gone in before.Select(b => b.Sprite).Distinct().Where(s => after.All(a => a.Sprite != s)))
            lines.Add($"{name(gone)} no longer shows in the clip; it stays in the sheet");
        var (bEnd, aEnd) = (before.Count == 0 ? 0 : before[^1].Start + before[^1].Length, after[^1].Start + after[^1].Length);
        if (bEnd != aEnd) lines.Add($"the clip runs {Frames(aEnd)} instead of {bEnd}");
        if (before.Count > 0 && before[0].Start != after[0].Start)
            lines.Add($"the clip's first key is on frame {after[0].Start + 1} instead of {before[0].Start + 1}");
        return lines;
    }

    private static double RateOf(string text) => UnityAnimReader.Read(text, "clip").SampleRate;

    private static IEnumerable<double> EventTimes(string text) =>
        UnityYaml.Parse(text, "clip").Select(d => d.Root["AnimationClip"]).OfType<UnityYamlNode>()
            .SelectMany(c => c["m_Events"]?.Items ?? [])
            .Select(e => e["time"] is { } t && t.TryDouble(out var v) ? v : double.NaN)
            .Where(double.IsFinite);

    /// <summary>
    /// The clip, read the way the scan reads it: inside the project, no link
    /// followed, under the size cap — and refused unless its bytes are plain
    /// UTF-8, since a rewrite that re-encoded them would change lines it never meant to.
    /// </summary>
    private static (byte[] Bytes, string Text) ReadClip(UnityProjectIndex index, string rel)
    {
        if (!index.Clips.Any(c => string.Equals(c.RelativePath, rel, StringComparison.OrdinalIgnoreCase)))
            throw new GameWriteBackException($"{rel}: the project's scan has no such clip");
        var full = ClipPath(index.Root, rel);
        using var fs = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 81920);
        using var ms = new MemoryStream();
        var buf = new byte[81920];
        int r;
        while ((r = fs.Read(buf, 0, buf.Length)) > 0)
        {
            if (ms.Length + r > index.MaxFileBytes)
                throw new FormatException($"{rel}: larger than {index.MaxFileBytes / (1024 * 1024)} MB; not read.");
            ms.Write(buf, 0, r);
        }
        var bytes = ms.ToArray();
        var text = Encoding.UTF8.GetString(bytes);
        if (!Encoding.UTF8.GetBytes(text).AsSpan().SequenceEqual(bytes))
            throw new FormatException($"{rel}: not plain UTF-8, so it cannot be rewritten without changing other lines");
        return (bytes, text);
    }

    /// <summary>A clip's full path, checked like a texture's: inside the root, an .anim, no link on the way.</summary>
    private static string ClipPath(string root, string rel)
    {
        var full = UnityProjectScanner.Inside(root, rel)
            ?? throw new GameWriteBackException($"{rel}: the path leaves the project");
        if (!full.EndsWith(".anim", StringComparison.OrdinalIgnoreCase))
            throw new GameWriteBackException($"{rel}: only .anim clips are written");
        NoLinks(root, full, rel);
        return full;
    }

    /// <summary>
    /// Stages the clip's rewrite beside it and proves it: the bytes are still
    /// the ones planned against, and the staged file reads back as the planned
    /// timing with everything else the clip animates unchanged.
    /// </summary>
    private static (string Full, string Temp, (long, DateTime) Stamp) StageClip(GameWriteBackPlan plan, GameClipEdit edit, UnityProjectIndex index)
    {
        var full = ClipPath(plan.Root, edit.Path);
        var stamp = Stamp(full);
        var (bytes, text) = ReadClip(index, edit.Path);
        if (Convert.ToHexStringLower(SHA256.HashData(bytes)) != edit.Hash)
            throw new GameWriteBackException($"{edit.Path} has changed since the preview; nothing was written");
        var temp = Path.Combine(Path.GetDirectoryName(full)!, "." + Path.GetFileName(full) + ".lightbox-write");
        ClearTemp(temp, edit.Path);
        using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            output.Write(new UTF8Encoding(false).GetBytes(edit.Text));
            output.Flush(flushToDisk: true);
        }

        var was = UnityAnimReader.Read(text, edit.Path);
        var staged = File.ReadAllText(temp, new UTF8Encoding(false));
        var now = UnityAnimReader.Read(staged, edit.Path + " (rewritten)");
        var track = now.Tracks.Count == 1 ? now.Tracks[0] : throw new GameWriteBackException($"{edit.Path}: the rewritten clip does not have one sprite curve; nothing was written");
        if (!UnityClipTiming.Exposures(track, now.SampleRate, now.StopTime).Exposures.SequenceEqual(edit.Exposures)
            || now.Name != was.Name || now.SampleRate != was.SampleRate || now.Loop != was.Loop || now.StartTime != was.StartTime
            || !now.Skipped.SequenceEqual(was.Skipped) || track.Path != was.Tracks[0].Path || track.ClassId != was.Tracks[0].ClassId)
            throw new GameWriteBackException($"{edit.Path}: the rewritten clip does not read back as planned; nothing was written");
        return (full, temp, stamp);
    }

    /// <summary>
    /// The record takes on the timing written: one exposure per key, each a copy
    /// of the record its drawing was made for — as it is now, so a hash a
    /// texture's write just updated is kept.
    /// </summary>
    /// <param name="added">
    /// A grown sheet's new sprites, by the drawing each was made for (Q315),
    /// which the record had no entry for. A drawing in neither is a blank key.
    /// </param>
    private static void RecordTiming(GameSourceTrack drawn, GameClipEdit edit, IReadOnlyDictionary<string, GameSourceFrame>? added = null)
    {
        var byId = new Dictionary<string, GameSourceFrame>(StringComparer.Ordinal);
        foreach (var f in drawn.Frames)
            if (f.Drawing is { } id) byId.TryAdd(id, f);
        if (added is not null)
            foreach (var (id, f) in added) byId[id] = f;
        var frames = new List<GameSourceFrame>(edit.Frames.Count);
        foreach (var (drawing, start, length) in edit.Frames)
        {
            var from = byId.GetValueOrDefault(drawing) ?? new GameSourceFrame();
            var copy = from.Clone();
            copy.Unkeyed = null;   // keyed now
            copy.Start = start;
            copy.Length = length;
            copy.Drawing = drawing;
            frames.Add(copy);
        }
        drawn.Frames = frames;
    }
}
