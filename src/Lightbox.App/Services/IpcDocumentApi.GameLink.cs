using Lightbox.App.ViewModels;
using Lightbox.Import.Unity;
using Lightbox.Raster;
using SkiaSharp;

namespace Lightbox.App.Services;

/// <summary>
/// The Unity link's agent surface (step 5 of docs/DESIGN-unity-link.md):
/// <c>list_game_clips</c>, <c>open_game_clip</c>, <c>preview_write_back</c>,
/// <c>preview_game_sheet_slicing</c>.
/// </summary>
/// <remarks>
/// <para>
/// <b>Only the game the artist linked.</b> No op takes a folder (S2): the
/// game is the project's link, set by the artist in the Game clips docker. A
/// clip is named by its path inside that game and must be one the scan found
/// — a path the agent composes is refused before anything is opened.
/// </para>
/// <para>
/// <b>The game is named, not located.</b> Its folder sits under the artist's
/// user directory, and what an agent is told goes to a model provider; every
/// string that leaves here has the folder taken out.
/// </para>
/// <para>
/// <b>No write.</b> The preview is the same plan the dialog shows, and writing
/// stays the artist's press of <i>Write back to game</i>.
/// </para>
/// <para>
/// These ops read files — a whole Unity project, an atlas — so they run
/// asynchronously: the scan and the import happen off the UI thread, as they
/// do for the docker, rather than freezing the app for an agent.
/// </para>
/// </remarks>
public sealed partial class IpcDocumentApi
{
    private const string NotLinked =
        "No game project is linked. The artist links the Unity project in the Game clips docker (Window menu); " +
        "an agent cannot choose the folder.";

    /// <summary>
    /// Every request's door: the game link's ops answer asynchronously, every
    /// other op as <see cref="Handle"/> does. Must be called on the UI thread.
    /// </summary>
    public async Task<IpcProtocol.Response> HandleAsync(IpcProtocol.Request request)
    {
        // The link as the request found it. It is per project, so the artist
        // opening another one while a scan or plan is under way changes it —
        // and a scrub that read it then would let this game's folder through.
        var linked = Vm.GameLinkRoot;
        // A Save is rendering the live document on a worker to write the game
        // (Q320). The window's cover keeps the artist's hand off it; this keeps
        // an agent's off it too.
        if (Vm.IsWritingToGame)
            return IpcProtocol.Response.Fail($"Lightbox is writing {Vm.WritingToGameClip} back to the game; try again in a moment.");
        try
        {
            return request.Op switch
            {
                "list_game_clips" => await ListGameClips(linked),
                "open_game_clip" => await OpenGameClip(request, linked),
                "preview_write_back" => await PreviewWriteBack(request, linked),
                "preview_game_sheet_slicing" => await PreviewGameSheetSlicing(request, linked),
                _ => Handle(request),
            };
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or KeyNotFoundException or InvalidOperationException
                                      or ArgumentException or IOException or UnauthorizedAccessException or FormatException
                                      or InvalidDataException or GameWriteBackException)
        {
            return IpcProtocol.Response.Fail(Scrub(e.Message, linked));
        }
    }

    /// <summary>The linked folder taken out of a message, so it names the game rather than locating it.</summary>
    private static string Scrub(string? text, string? linked)
    {
        if (string.IsNullOrEmpty(text) || linked is not { Length: > 0 } root) return text ?? "";
        var name = Path.GetFileName(root.TrimEnd('\\', '/'));
        // The root as linked, and as the scanner writes it into its own
        // messages (Path.GetFullPath: separators normalised, dot segments
        // gone) — each in both slash forms, longest first.
        string? full = null;
        try { full = Path.GetFullPath(root); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { }
        var forms = new[] { root, full }.OfType<string>()
            .Select(r => r.TrimEnd('\\', '/'))
            .SelectMany(r => new[] { r, r.Replace('\\', '/'), r.Replace('/', '\\') })
            .Where(r => r.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).OrderByDescending(r => r.Length);
        foreach (var form in forms) text = text.Replace(form, name, StringComparison.OrdinalIgnoreCase);
        return text;
    }

    /// <summary>An agent's string as echoed back: no longer than a path is.</summary>
    private static string Shortened(string? text) =>
        text is null ? "" : text.Length <= 200 ? text : text[..200] + "…";

    /// <summary>
    /// The linked game's index, read through the docker so the two share one
    /// scan — or why there is none.
    /// </summary>
    private async Task<(string Root, UnityProjectIndex Index)> LinkedGame(string? linked)
    {
        if (linked is not { Length: > 0 } root) throw new InvalidOperationException(NotLinked);
        var clips = Vm.GameClips;
        if (clips.Busy) throw new InvalidOperationException("The Game clips docker is reading the game. Try again in a moment.");
        await clips.EnsureScanned();
        if (clips.Index is not { } index || !string.Equals(clips.Root, root, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(Scrub(clips.Status, root));
        return (root, index);
    }

    // ---- list_game_clips -----------------------------------------------------------

    private async Task<IpcProtocol.Response> ListGameClips(string? linked)
    {
        var (root, index) = await LinkedGame(linked);
        return IpcProtocol.Response.Success(new
        {
            Game = Path.GetFileName(root.TrimEnd('\\', '/')),
            Clips = index.Clips.OrderBy(c => c.RelativePath, StringComparer.OrdinalIgnoreCase).Select(c => new
            {
                Clip = c.RelativePath,
                Name = GameClipsViewModel.Name(c),
                c.Folder,
                Length = Math.Max(1, (int)Math.Round(Math.Max(0, c.Clip.StopTime - c.Clip.StartTime) * c.Clip.SampleRate)),
                Fps = c.Clip.SampleRate,
                SharesSpritesWith = c.Clip.Tracks.SelectMany(t => t.Keys).Select(k => k.Sprite).OfType<UnitySpriteRef>().Distinct()
                    .SelectMany(index.ClipsUsing)
                    .Where(p => !string.Equals(p, c.RelativePath, StringComparison.OrdinalIgnoreCase))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Select(p => Path.GetFileNameWithoutExtension(p))
                    .Order(StringComparer.OrdinalIgnoreCase)
                    .ToList(),
            }).ToList(),
            Unreadable = index.Problems.Select(p => new { File = p.RelativePath, Reason = Scrub(p.Reason, root) }).ToList(),
        });
    }

    // ---- open_game_clip ------------------------------------------------------------

    private sealed class OpenGameClipRef
    {
        public string? Clip { get; set; }
    }

    private async Task<IpcProtocol.Response> OpenGameClip(IpcProtocol.Request request, string? linked)
    {
        var p = Payload<OpenGameClipRef>(request);
        var (root, index) = await LinkedGame(linked);
        // Matched against what the scan found, never resolved as a path: a
        // clip the game does not list does not exist as far as an agent goes.
        var wanted = (p.Clip ?? "").Trim().Replace('\\', '/');
        var entry = index.Clips.FirstOrDefault(c => string.Equals(c.RelativePath, wanted, StringComparison.OrdinalIgnoreCase))
                    ?? throw new ArgumentException($"The linked game has no clip \"{Scrub(Shortened(p.Clip), root)}\". Use a clip path exactly as list_game_clips gives it.");
        var clips = Vm.GameClips;
        if (!clips.TryHold()) throw new InvalidOperationException("The Game clips docker is busy. Try again in a moment.");
        try
        {
            var name = GameClipsViewModel.Name(entry);
            var notes = await clips.OpenClip(index, entry, name);
            return IpcProtocol.Response.Success(new
            {
                Opened = name,
                entry.Clip.SampleRate,
                Notes = notes.Select(n => Scrub(n, root)).ToList(),
            });
        }
        finally
        {
            clips.Release();
        }
    }

    // ---- preview_game_sheet_slicing (Q309) --------------------------------------------

    private sealed class GameSheetRef
    {
        public string? Texture { get; set; }
    }

    /// <summary>The most sprites listed one by one; past it, a summary per row.</summary>
    /// <remarks>
    /// The list is the token half of this reply and the picture the byte half
    /// (docs/DESIGN-ai-payload.md): a 300-sprite sheet listed in full costs
    /// more text than its picture costs tokens, and tells the agent nothing the
    /// checks and the rows do not.
    /// </remarks>
    internal const int MaxListedSprites = 64;

    /// <summary>The most sprite names, read from the game's own <c>.meta</c>, echoed back.</summary>
    internal const int MaxListedNames = 20;

    /// <summary>
    /// How Lightbox would slice a sheet of the linked game, and the picture the
    /// artist confirms. A sheet is one the scan found by its <c>.meta</c>'s guid,
    /// never a path the agent made up; and nothing is written — the write is
    /// the artist's <i>Write slicing</i> in File ▸ Slice game sheet.
    /// </summary>
    private async Task<IpcProtocol.Response> PreviewGameSheetSlicing(IpcProtocol.Request request, string? linked)
    {
        var p = Payload<GameSheetRef>(request);
        var (root, index) = await LinkedGame(linked);
        var asked = (p.Texture ?? "").Replace('\\', '/');

        // Everything that touches a file runs off the UI thread, the check that
        // the sheet is the game's own included.
        var (texture, plan, png) = await Task.Run(() =>
        {
            // Through the same check the write uses — inside the game, a PNG, no
            // link on the way — before any file is opened, so an agent's path
            // never reads through a link even to be refused.
            string? full;
            try { full = GameLinkWriteBack.FullPath(root, asked); }
            catch (GameWriteBackException) { full = null; }
            string? known = null;
            if (full is not null && File.Exists(full + ".meta") && !UnityProjectScanner.IsLink(full + ".meta")
                && UnityYaml.Parse(UnityProjectScanner.ReadBounded(full + ".meta", UnityYaml.MaxChars, asked + ".meta"), asked + ".meta")
                    .FirstOrDefault()?.Root["guid"]?.Text is { } guid
                && index.AssetPath(guid) is { } indexed
                && string.Equals(indexed, asked, StringComparison.OrdinalIgnoreCase))
                known = indexed;   // the game's own spelling, not the agent's
            if (known is null)
                throw new ArgumentException($"\"{Shortened(p.Texture)}\" is not a PNG sprite sheet the linked game has. " +
                                            "Name one by its path inside the game, as Assets/Hero/Hero.png.");
            var plan = GameSheetSlice.Plan(root, known);
            using var bmp = GameSheetSlice.Picture(plan, maxSide: 1500);
            if (bmp is null) return (known, plan, (string?)null);
            using var image = SKImage.FromBitmap(bmp);
            using var data = image.Encode(SKEncodedImageFormat.Png, 100);
            return (known, plan, Convert.ToBase64String(data.AsSpan()));
        });

        static double R(double v) => Math.Round(v, 3);
        var reply = new Dictionary<string, object>
        {
            ["game"] = Path.GetFileName(root.TrimEnd('\\', '/')),
            ["texture"] = texture,
            ["width"] = plan.Width,
            ["height"] = plan.Height,
            ["canWrite"] = plan.CanWrite,
        };
        if (plan.Refused is { } refused) reply["refused"] = Scrub(refused, root);
        if (GameSheetSlice.HowFound(plan.Slicing) is { Length: > 0 } how) reply["howFound"] = how;
        if (plan.Slicing.Checks.Count > 0)
            reply["checks"] = plan.Slicing.Checks.Select(c => new { check = c.Check.ToString(), passed = c.Passed, detail = c.Detail }).ToList();
        reply["attempts"] = plan.Slicing.Attempts.Count;
        if (plan.Sprites.Count > 0)
        {
            reply["spritesTotal"] = plan.Sprites.Count;
            reply["spriteNames"] = $"{GameSheetSlice.SpriteName(texture, 0)} … {GameSheetSlice.SpriteName(texture, plan.Sprites.Count - 1)}, in reading order";
            reply["rows"] = plan.Slicing.Cells.GroupBy(c => c.Row).Select(g => new
            {
                row = g.Key + 1,
                sprites = g.Count(),
                pivots = g.First().Grounded ? "feet" : "centre",
            }).ToList();
            // [x, y, width, height, pivotX, pivotY]: Unity's convention, rounded
            // here only — the .meta gets the unrounded pivot.
            if (plan.Sprites.Count <= MaxListedSprites)
                reply["sprites"] = plan.Sprites.Select(s => new[] { s.X, s.Y, s.Width, s.Height, R(s.PivotX), R(s.PivotY) }).ToList();
        }
        if (plan.Meta is { } meta)
        {
            // Names read out of the game's file: counted, few, and shortened.
            if (meta.Removed.Count > 0)
            {
                reply["removedCount"] = meta.Removed.Count;
                reply["removed"] = meta.Removed.Take(MaxListedNames).Select(Shortened).ToList();
            }
            if (meta.Kept.Count > 0) reply["keptCount"] = meta.Kept.Count;
        }
        if (png is not null) reply["pngBase64"] = png;
        return IpcProtocol.Response.Success(reply);
    }

    // ---- preview_write_back ----------------------------------------------------------

    private sealed class PreviewWriteBackRef
    {
        public bool ClipOverflow { get; set; }
    }

    /// <summary>
    /// The most sprites pictured in one preview. Eleven rows of a 128-pixel
    /// cell come to 1,504 pixels tall, under the ~1,568 a client scales an
    /// image's long edge down to — past it the picture would be resampled and
    /// the whole-pixel enlargement of pixel art lost. The report lists them all.
    /// </summary>
    internal const int MaxPictured = 11;

    private async Task<IpcProtocol.Response> PreviewWriteBack(IpcProtocol.Request request, string? linked)
    {
        var p = request.Payload is null ? new PreviewWriteBackRef() : Payload<PreviewWriteBackRef>(request);
        if (Vm.Doc.GameSource is null)
            throw new InvalidOperationException("The document being worked on was not opened from a game clip. Open one with open_game_clip first.");
        if (linked is not { Length: > 0 } root) throw new InvalidOperationException(NotLinked);
        if (GameLinkWriteBack.FolderProblem(root, Vm.Doc, agent: true) is { } problem) throw new InvalidOperationException(problem);

        // A copy, taken here on the UI thread: the plan renders on the pool, and
        // the artist may go on drawing while it does — the live document read
        // from another thread could tear.
        var doc = Lightbox.Core.Serialization.DocJson.Clone(Vm.Doc);
        var options = new GameWriteBackOptions { ClipOverflow = p.ClipOverflow, BackupDirectory = null };
        var plan = await Task.Run(() => GameLinkWriteBack.Plan(doc, UnityProjectScanner.Scan(root), options));

        // Blocking rows first, so a capped picture never drops the reason the
        // write is stopped; then the rest in clip order.
        var candidates = plan.Cells.Where(c => c.Drawn is not null || (c.Blocks && c.Current is not null))
            .OrderBy(c => c.Blocks ? 0 : 1).ThenBy(c => c.Frames.Count == 0 ? int.MaxValue : c.Frames[0]).ToList();
        var pictured = candidates.Take(MaxPictured).ToList();
        var png = await Task.Run(() => Comparison(pictured));
        var shared = plan.Cells.Where(c => c.Status == GameWriteBackStatus.Ready && c.SharedWith.Count > 0)
            .SelectMany(c => c.SharedWith).Select(Path.GetFileNameWithoutExtension).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        return IpcProtocol.Response.Success(new
        {
            plan.CanWrite,
            Refused = plan.Refused is null ? null : Scrub(plan.Refused, root),
            Sprites = plan.Cells.Select(c => new
            {
                c.Name,
                Status = Status(c.Status),
                Frames = c.Frames.ToList(),
                Reason = c.Reason is null ? null : Scrub(c.Reason, root),
                SharedWith = c.SharedWith.Select(Path.GetFileNameWithoutExtension).ToList(),
                InkPastCell = c.Overflow == default ? null : new { c.Overflow.Left, c.Overflow.Top, c.Overflow.Right, c.Overflow.Bottom },
                InkWillBeCut = c.Overflow != default && c.Status == GameWriteBackStatus.Ready ? true : (bool?)null,
                // A sprite a grown sheet gains for a drawing that had none (Q315).
                New = c.Added ? true : (bool?)null,
            }).ToList(),
            Notes = plan.Notes.Select(n => Scrub(n, root)).ToList(),
            // The clip's timing (Q311): what the drawing layer's holds and order
            // would change in the .anim, as 0-based frames like the sprites'.
            Timing = new
            {
                Status = plan.Timing.Status switch
                {
                    GameTimingStatus.Ready => "ready",
                    GameTimingStatus.NotWritten => "notWritten",
                    GameTimingStatus.Stale => "stale",
                    _ => "unchanged",
                },
                Reason = plan.Timing.Reason is null ? null : Scrub(plan.Timing.Reason, root),
                plan.Timing.Clip,
                Changes = plan.Timing.Changes.Select(c => Scrub(c, root)).ToList(),
                Before = plan.Timing.Before.Select(e => new { e.Start, e.Length, e.Sprite }).ToList(),
                After = plan.Timing.After.Select(e => new { e.Start, e.Length, e.Sprite }).ToList(),
            },
            // Sheets with no real transparency (Q312): the redraw is laid on this colour, not left see-through.
            LaidOnBackground = plan.Backgrounds.Count == 0 ? null : plan.Backgrounds.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase).Select(kv => new
            {
                Texture = Scrub(kv.Key, root),
                Colour = kv.Value.Hex,
                StaysRgb = kv.Value.AlphaChannel ? (bool?)null : true,
            }).ToList(),
            Pictured = pictured.Select((c, i) => new { Row = i + 1, c.Name, Status = Status(c.Status), Frames = c.Frames.ToList(), New = c.Added ? true : (bool?)null }).ToList(),
            PicturedOmitted = candidates.Count > pictured.Count ? candidates.Count - pictured.Count : (int?)null,
            PngBase64 = png,
            Next = string.Join(" ", new[]
            {
                "Nothing has been written.",
                plan.CanWrite
                    ? "The artist writes with File > Write back to game, which shows this same check and asks first."
                    : "Nothing can be written until the sprites that block it are dealt with.",
                plan.Timing.Status switch
                {
                    GameTimingStatus.Ready => $"Writing would also rewrite the clip's timing to the drawing layer's ({plan.Timing.Changes.Count} change{(plan.Timing.Changes.Count == 1 ? "" : "s")}).",
                    GameTimingStatus.NotWritten => "The clip's timing differs from the drawing layer's but would not be written; timing.reason says why.",
                    GameTimingStatus.Stale => "The clip's timing was changed in Unity as well as here, so nothing can be written until the clip is reopened.",
                    _ => null,
                },
                shared.Count == 0 ? null
                    : $"Writing would also change {string.Join(", ", shared)}, which show some of the same sprites: tell the artist before they write.",
            }.OfType<string>()),
        });
    }

    private static string Status(GameWriteBackStatus s) => s switch
    {
        GameWriteBackStatus.Ready => "ready",
        GameWriteBackStatus.NotDrawn => "notDrawn",
        GameWriteBackStatus.Skipped => "skipped",
        GameWriteBackStatus.Overflow => "overflow",
        GameWriteBackStatus.Conflict => "conflict",
        _ => "stale",
    };

    /// <summary>The largest side a pictured cell is drawn at.</summary>
    internal const int CellSide = 128;

    internal const int Gap = 8;

    /// <summary>
    /// How much each row is scaled. One scale for every row when the cells are
    /// within twice each other's size — the usual clip, where an artist judges
    /// whether a redraw is too big by comparing rows — taken from the largest;
    /// each row its own only when the sizes are too far apart to share one.
    /// Enlarged by whole pixels (at most 4×), so pixel art stays crisp.
    /// </summary>
    internal static List<double> Scales(IReadOnlyList<(int W, int H)> cells)
    {
        static double Fit(int side) => side <= 0 ? 1 : side >= CellSide ? (double)CellSide / side : Math.Min(4, CellSide / side);
        var sides = cells.Select(c => Math.Max(c.W, c.H)).ToList();
        if (sides.Count == 0) return [];
        var largest = sides.Max();
        var common = sides.All(s => s * 2 >= largest);
        return sides.Select(s => Fit(common ? largest : s)).ToList();
    }

    /// <summary>
    /// One row per pictured sprite: the game's cell on the left, the artist's
    /// redraw on the right — for a blocked sprite too, since that is the one
    /// whose redraw most needs seeing — on a checkerboard so transparency
    /// reads, with the sprite's pivot marked on both so a foot that slid shows.
    /// Enlarged by nearest pixels, reduced by filtering (nearest would make a
    /// painted line crawl). Null when there is nothing to picture.
    /// </summary>
    private static string? Comparison(IReadOnlyList<GameWriteBackCell> cells)
    {
        if (cells.Count == 0) return null;
        var scales = Scales([.. cells.Select(c => (c.Cell.Width, c.Cell.Height))]);
        var width = Gap + 2 * (CellSide + Gap);
        var height = Gap + cells.Count * (CellSide + Gap);
        using var surface = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul));
        using var canvas = new SKCanvas(surface);
        canvas.Clear(new SKColor(48, 48, 48));
        using var band = new SKPaint { Color = new SKColor(60, 60, 60) };
        using var light = new SKPaint { Color = new SKColor(200, 200, 200) };
        using var dark = new SKPaint { Color = new SKColor(150, 150, 150) };
        using var pivot = new SKPaint { Color = Rendering.OverlayStyle.Accent, StrokeWidth = 1, IsAntialias = false };
        for (var i = 0; i < cells.Count; i++)
        {
            var c = cells[i];
            var top = Gap + i * (CellSide + Gap);
            if (i % 2 == 1) canvas.DrawRect(SKRect.Create(0, top - Gap / 2f, width, CellSide + Gap), band);   // rows count at a glance
            var w = Math.Max(1, (int)(c.Cell.Width * scales[i]));
            var h = Math.Max(1, (int)(c.Cell.Height * scales[i]));
            var sampling = scales[i] >= 1
                ? new SKSamplingOptions(SKFilterMode.Nearest)
                : new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear);
            for (var side = 0; side < 2; side++)
            {
                // Centred in its slot, so rows of one size line up.
                var rect = SKRect.Create(Gap + side * (CellSide + Gap) + (CellSide - w) / 2, top + (CellSide - h) / 2, w, h);
                for (var y = rect.Top; y < rect.Bottom; y += 8)
                for (var x = rect.Left; x < rect.Right; x += 8)
                    canvas.DrawRect(SKRect.Create(x, y, Math.Min(8, rect.Right - x), Math.Min(8, rect.Bottom - y)),
                        ((int)((x - rect.Left) / 8) + (int)((y - rect.Top) / 8)) % 2 == 0 ? light : dark);
                using var bmp = Views.GameWriteBackDialog.Cell(side == 0 ? c.Current : c.Drawn ?? c.Current, c.Cell.Width, c.Cell.Height);
                if (bmp is not null)
                {
                    using var image = SKImage.FromBitmap(bmp);
                    canvas.DrawImage(image, rect, sampling);
                }
                if (c.Pivot is { Length: 2 } pv)
                {
                    var px = (float)Math.Round(rect.Left + pv[0] * w) + 0.5f;
                    var py = (float)Math.Round(rect.Top + (1 - pv[1]) * h) + 0.5f;
                    canvas.DrawLine(px - 5, py, px + 5, py, pivot);
                    canvas.DrawLine(px, py - 5, px, py + 5, pivot);
                }
            }
        }
        return PngCodec.Encode(surface);
    }
}
