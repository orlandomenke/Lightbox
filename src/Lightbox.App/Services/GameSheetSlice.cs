using Lightbox.Core.Timeline;
using Lightbox.Import.Unity;
using SkiaSharp;

namespace Lightbox.App.Services;

/// <summary>
/// What slicing one sheet of the linked game would do: the cut, its checks,
/// the sprites as Unity will hold them, and what happens to the ones it had.
/// </summary>
/// <param name="Texture">The sheet's path inside the game, forward slashes.</param>
/// <param name="Rgba">The sheet's pixels, for the picture; null when it could not be read.</param>
/// <param name="Meta">The <c>.meta</c> as it would be written; null when it cannot be.</param>
/// <param name="Problem">Why nothing can be written, before any check is looked at; null when the checks decide.</param>
/// <param name="PngHash">The sheet's bytes when previewed, so the write can tell a change by content, not by date.</param>
/// <param name="MetaHash">The <c>.meta</c>'s bytes when previewed, likewise.</param>
public sealed record GameSheetSlicePlan(
    string Root,
    string Texture,
    int Width,
    int Height,
    byte[]? Rgba,
    GameSheetSlicing Slicing,
    IReadOnlyList<UnitySpriteRect> Sprites,
    UnityMetaSpriteWrite? Meta,
    string? Problem,
    string PngHash,
    string MetaHash)
{
    /// <summary>Every check passed and the <c>.meta</c> can take the result.</summary>
    public bool CanWrite => Problem is null && Meta is not null && Slicing.Passed;

    /// <summary>Why the write is off, in one sentence an artist can act on; null when it is on.</summary>
    public string? Refused => Problem ?? Slicing.Refused
        ?? (Slicing.Passed ? null : "the slicing failed its checks: "
            + string.Join("; ", Slicing.Checks.Where(c => !c.Passed).Select(c => c.Detail)));
}

/// <summary>What a write did.</summary>
/// <param name="Backup">Where the old <c>.meta</c> was copied, or null when no copy was kept.</param>
public sealed record GameSheetSliceResult(string Texture, int Sprites, string? Backup, UnityMetaSpriteWrite Meta);

/// <summary>
/// Slicing a sheet of the linked Unity game: Lightbox cuts it, the artist
/// confirms the picture, then the rects and pivots go into the <c>.meta</c> (Q309).
/// </summary>
/// <remarks>
/// <para>
/// The write is the one place Lightbox writes a Unity file other than a
/// texture, so it is built like the texture write-back it sits beside: the
/// path checked inside the game with no link followed, the new text proved to
/// read back as exactly the confirmed slicing before anything moves, both
/// files checked unchanged since the preview, the old <c>.meta</c> copied out
/// of the project first, and the replacement a rename, never a rewrite in place.
/// </para>
/// </remarks>
public static class GameSheetSlice
{
    /// <summary>
    /// Decoded bytes a sheet may cost to slice: 64 megapixels, far past any
    /// game sheet. The cut holds the pixels and the picture a scaled copy, so
    /// this bounds what one preview — an agent's included — can take.
    /// </summary>
    public const long MaxDecodedBytes = 256L << 20;

    /// <summary>The sprites' names: the texture's own name and a number, as Unity's Sprite Editor names them.</summary>
    public static string SpriteName(string texture, int index) =>
        $"{Path.GetFileNameWithoutExtension(texture)}_{index}";

    /// <summary>Read the sheet and its <c>.meta</c>, slice, check, and work out the write. Writes nothing.</summary>
    /// <param name="texture">Inside <paramref name="root"/>, as the artist or the agent named it.</param>
    public static GameSheetSlicePlan Plan(string root, string texture)
    {
        var rel = texture.Replace('\\', '/');
        var full = GameLinkWriteBack.FullPath(root, rel);
        var metaPath = full + ".meta";
        GameSheetSlicePlan Fail(string why, GameSheetSlicing? slicing = null, int w = 0, int h = 0, byte[]? rgba = null) =>
            new(root, rel, w, h, rgba, slicing ?? new GameSheetSlicing([], GameSheetSlicer.Start, [], [], null),
                [], null, why, "", "");

        if (!File.Exists(full)) return Fail($"{rel} is not in the game");
        if (!File.Exists(metaPath))
            return Fail($"{rel} has no .meta yet: open the game in Unity once so it imports the texture, then slice it");
        if (UnityProjectScanner.IsLink(metaPath)) return Fail($"{rel}.meta is a link; links are not followed");
        var pngHash = Hash(full);
        var metaHash = Hash(metaPath);

        byte[] rgba;
        int width, height;
        using (var stream = File.OpenRead(full))
        using (var rows = PngRows.Open(stream, rel))
        {
            (width, height) = (rows.Width, rows.Height);
            if (!rows.HasAlpha)
                return Fail($"{rel} has no alpha channel, so nothing on it says where a sprite ends", w: width, h: height);
            if ((long)width * height * 4 > MaxDecodedBytes)
                return Fail($"{rel} is {width}×{height}, larger than Lightbox slices", w: width, h: height);
            rgba = new byte[width * height * 4];
            for (var y = 0; y < height; y++)
                if (!rows.ReadRow(rgba.AsSpan(y * width * 4, width * 4)))
                    throw new FormatException($"{rel}: the image ends early.");
        }

        var slicing = GameSheetSlicer.Slice(rgba, width, height);
        // Lightbox counts rows down from the top; Unity counts them up.
        var sprites = slicing.Cells.Select((c, i) => new UnitySpriteRect(SpriteName(rel, i),
            c.Rect.X, height - c.Rect.Bottom, c.Rect.Width, c.Rect.Height, c.PivotX, c.PivotY)).ToList();

        var metaText = UnityProjectScanner.ReadBounded(metaPath, UnityYaml.MaxChars, rel + ".meta");
        UnityMetaSpriteWrite? meta = null;
        string? problem = null;
        try
        {
            meta = UnityTextureMetaWriter.WithSprites(metaText, rel + ".meta", Path.GetFileNameWithoutExtension(rel), sprites);
            // The names the sprites took: an old sprite's, where a cell covers one (Q316).
            sprites = meta.Sprites.ToList();
            Prove(meta.Text, rel, width, height, sprites);
        }
        catch (FormatException e)
        {
            (meta, problem) = (null, e.Message);
        }
        return new GameSheetSlicePlan(root, rel, width, height, rgba, slicing, sprites, meta, problem, pngHash, metaHash);
    }

    /// <summary>
    /// The new <c>.meta</c> read back by the same reader the link opens clips
    /// with, sprite by sprite: what the artist confirmed is what Unity gets.
    /// </summary>
    private static void Prove(string text, string rel, int width, int height, IReadOnlyList<UnitySpriteRect> sprites)
    {
        var read = UnityTextureMetaReader.Read(text, rel + ".meta", Path.GetFileNameWithoutExtension(rel), width, height);
        if (read.Problems.Count > 0) throw new FormatException($"{rel}.meta would not read back: {read.Problems[0]}");
        if (read.SpriteMode != UnityTextureMeta.ModeMultiple || read.Slices.Count != sprites.Count)
            throw new FormatException($"{rel}.meta would not read back as {sprites.Count} sprites");
        for (var i = 0; i < sprites.Count; i++)
        {
            var (s, r) = (sprites[i], read.Slices[i]);
            if (s.Name != r.Name || s.X != r.UnityX || s.Y != r.UnityY || s.Width != r.Width || s.Height != r.Height
                || s.PivotX != r.PivotX || s.PivotY != r.PivotY)
                throw new FormatException($"{rel}.meta would not read back {s.Name} as written");
        }
    }

    /// <summary>
    /// Write the confirmed slicing into the <c>.meta</c>. Refused unless the
    /// plan passed every check and neither file changed since it was made.
    /// </summary>
    /// <param name="backupDirectory">Where the old <c>.meta</c> is copied first, outside the game; null keeps none.</param>
    /// <exception cref="GameWriteBackException">Why nothing was written.</exception>
    public static GameSheetSliceResult Write(GameSheetSlicePlan plan, string? backupDirectory)
    {
        if (!plan.CanWrite) throw new GameWriteBackException(plan.Refused ?? "nothing to write");
        var full = GameLinkWriteBack.FullPath(plan.Root, plan.Texture);
        var metaPath = full + ".meta";
        if (UnityProjectScanner.IsLink(metaPath)) throw new GameWriteBackException($"{plan.Texture}.meta is a link; links are not followed");
        void Unchanged(string when)
        {
            if (Hash(full) != plan.PngHash || Hash(metaPath) != plan.MetaHash)
                throw new GameWriteBackException($"{plan.Texture} or its .meta changed {when}; nothing was written. Preview again.");
        }
        Unchanged("since the preview");

        var temp = Path.Combine(Path.GetDirectoryName(metaPath)!, "." + Path.GetFileName(metaPath) + ".lightbox-write");
        try
        {
            string? backup = null;
            if (backupDirectory is { } root)
            {
                var dir = Path.Combine(root, DateTime.Now.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture)
                    + "-" + Guid.NewGuid().ToString("N")[..8]);
                backup = Path.Combine(dir, Path.GetRelativePath(plan.Root, metaPath));
                Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                File.Copy(metaPath, backup, overwrite: false);
            }

            GameLinkWriteBack.ClearTemp(temp, plan.Texture + ".meta");
            // Unity writes its .meta files as UTF-8 without a byte-order mark; so does this.
            var bytes = new System.Text.UTF8Encoding(false).GetBytes(plan.Meta!.Text);
            using (var fs = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                fs.Write(bytes);
            // Again, as late as it can be: Unity reimporting between the preview
            // and the press is the case this is for.
            Unchanged("while it was being rewritten");
            File.Move(temp, metaPath, overwrite: true);
            if (!File.ReadAllBytes(metaPath).AsSpan().SequenceEqual(bytes))
                throw new GameWriteBackException($"{plan.Texture}.meta does not read back as written" +
                    (backup is null ? "" : $"; the old one is at {backup}"));
            return new GameSheetSliceResult(plan.Texture, plan.Sprites.Count, backup, plan.Meta);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new GameWriteBackException($"the slicing was not written: {e.Message}", e);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>The file's content, as a hash: a same-size change with its date put back is still a change.</summary>
    private static string Hash(string path)
    {
        if (!File.Exists(path)) return "";
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream));
    }

    // ---- the picture ---------------------------------------------------------------

    /// <summary>
    /// The sheet with every rect outlined, each row's foot baseline drawn
    /// under it, and each pivot marked: the picture the artist confirms.
    /// </summary>
    /// <param name="maxSide">The picture's longest side; small sheets are enlarged by whole pixels to reach it.</param>
    /// <returns>Null when the sheet could not be read, so there is nothing to picture.</returns>
    public static SKBitmap? Picture(GameSheetSlicePlan plan, int maxSide = 1400)
    {
        if (plan.Rgba is null || plan.Width <= 0 || plan.Height <= 0)
            return null;
        var longest = Math.Max(plan.Width, plan.Height);
        var scale = longest >= maxSide ? maxSide / (float)longest : Math.Max(1, maxSide / longest);
        var (w, h) = ((int)Math.Ceiling(plan.Width * scale), (int)Math.Ceiling(plan.Height * scale));

        using var sheet = new SKBitmap(new SKImageInfo(plan.Width, plan.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        System.Runtime.InteropServices.Marshal.Copy(plan.Rgba, 0, sheet.GetPixels(), plan.Rgba.Length);
        using var image = SKImage.FromBitmap(sheet);

        var picture = new SKBitmap(w, h, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var canvas = new SKCanvas(picture);
        // A checkerboard behind the art, so transparency reads as transparency.
        using (var light = new SKPaint { Color = new SKColor(0x4A, 0x4A, 0x52) })
        using (var dark = new SKPaint { Color = new SKColor(0x3A, 0x3A, 0x42) })
        {
            const int tile = 8;
            for (var y = 0; y < h; y += tile)
            for (var x = 0; x < w; x += tile)
                canvas.DrawRect(x, y, tile, tile, ((x + y) / tile) % 2 == 0 ? light : dark);
        }
        canvas.DrawImage(image, SKRect.Create(0, 0, w, h), new SKSamplingOptions(SKFilterMode.Nearest));

        var failed = plan.Slicing.Checks.Any(c => !c.Passed);
        using var outline = new SKPaint { Color = failed ? new SKColor(0xFF, 0x50, 0x50) : Rendering.OverlayStyle.Accent, Style = SKPaintStyle.Stroke, StrokeWidth = 1 };
        using var ground = new SKPaint { Color = Rendering.OverlayStyle.Reference, StrokeWidth = 1 };
        using var pivot = new SKPaint { Color = Rendering.OverlayStyle.Reference, IsAntialias = true };
        // A ground line under each grounded row; an effects row has none (Q317).
        foreach (var row in plan.Slicing.Cells.Where(c => c.Grounded).GroupBy(c => c.Row))
        {
            var y = row.First().Baseline * scale - 0.5f;
            canvas.DrawLine(row.Min(c => c.Rect.X) * scale, y, row.Max(c => c.Rect.Right) * scale, y, ground);
        }
        foreach (var c in plan.Slicing.Cells)
        {
            canvas.DrawRect(c.Rect.X * scale + 0.5f, c.Rect.Y * scale + 0.5f, c.Rect.Width * scale - 1, c.Rect.Height * scale - 1, outline);
            canvas.DrawCircle((float)((c.Rect.X + c.PivotX * c.Rect.Width) * scale), (float)(c.PivotPixelY * scale), Math.Max(1.5f, scale), pivot);
        }
        return picture;
    }

    /// <summary>One sentence on how the slicing was found, for the dialog and the agent.</summary>
    public static string HowFound(GameSheetSlicing s)
    {
        if (s.Refused is not null || s.Attempts.Count == 0) return "";
        var n = s.Attempts.Count;
        var settings = $"noise floor {s.Settings.AlphaFloor}, gap {s.Settings.Gap} px, detached parts {(s.Settings.MergeDetached ? "joined to their figure" : "kept apart")}";
        var found = n == 1 ? $"Found first time ({settings})."
            : s.Passed ? $"Found on try {n} ({settings})."
            : $"No settings passed every check in {n} tries; the closest is shown ({settings}).";
        var effects = s.EffectRows;
        return effects.Count == 0 ? found
            : found + $" {(effects.Count == 1 ? "Row" : "Rows")} {string.Join(", ", effects.Select(r => r + 1))} "
              + $"{(effects.Count == 1 ? "has" : "have")} no common ground, so {(effects.Count == 1 ? "it is" : "they are")} "
              + "treated as effects and pivoted at each sprite's centre.";
    }
}
