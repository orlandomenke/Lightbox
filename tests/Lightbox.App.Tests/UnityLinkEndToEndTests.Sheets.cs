using System.Text;
using System.Text.Json;
using Avalonia.Headless.XUnit;
using Lightbox.App.Services;
using Lightbox.App.ViewModels;
using Lightbox.App.Views;
using Lightbox.Core.Timeline;
using Lightbox.Mcp;
using ModelContextProtocol.Protocol;
using SkiaSharp;

namespace Lightbox.App.Tests;

/// <summary>
/// The same round trip on sheets nobody made for the test: every PNG in the
/// folder <c>LIGHTBOX_UNITY_E2E_SHEETS</c> names. Local-only twice over: it
/// needs Unity, and the sheets are whatever the owner has on disk. They are
/// copied into the generated fixture project, never into the repository.
/// </summary>
/// <remarks>
/// A real sheet has no slicing yet, so each is sliced the way an artist would
/// get it: Unity's Automatic slicing first; when the run's checks reject that,
/// Lightbox's game-sheet slicer (Q309), confirmed in its dialog, which writes
/// the slicing into the <c>.meta</c> for Unity to read; and last a grid the run
/// was told, <c>LIGHTBOX_UNITY_E2E_GRIDS="a.png=8x2;b.png=4x3"</c>.
/// Which one cut each sheet is reported, and so is a sheet none of them could.
/// </remarks>
public partial class UnityLinkEndToEndTests
{
    private const string SheetsDir = "Assets/LightboxE2E/Sheets";

    private sealed record SheetResult(string File, string Slicer, int Sprites, string Edited, string Outcome);

    [AvaloniaFact(Timeout = 60 * 60 * 1000)]
    public async Task EveryRealSheetSurvivesTheRoundTrip()
    {
        var folder = Environment.GetEnvironmentVariable("LIGHTBOX_UNITY_E2E_SHEETS");
        var (unity, skip) = await UnityEditorSession.Find(output.WriteLine);
        if (unity is null) Assert.Skip(skip!);
        await using var session = unity;
        if (folder is not { Length: > 0 } || !Directory.Exists(folder))
            Assert.Skip("Name a folder of sprite sheets with LIGHTBOX_UNITY_E2E_SHEETS (scripts/unity_e2e.py --sheets DIR).");
        var files = Directory.GetFiles(folder, "*.png").Order(StringComparer.OrdinalIgnoreCase).ToList();
        if (files.Count == 0) Assert.Skip($"No PNGs in {folder}.");

        await unity.Start();
        await unity.EvalCode($"UnityEditor.AssetDatabase.DeleteAsset(\"{SheetsDir}\"); System.IO.Directory.CreateDirectory(\"{SheetsDir}\"); UnityEditor.AssetDatabase.Refresh(); return \"ready\";");
        var grids = Grids();
        var results = new List<SheetResult>();
        for (var i = 0; i < files.Count; i++)
        {
            var file = files[i];
            output.WriteLine($"==== {Path.GetFileName(file)}");
            try
            {
                results.Add(await RoundTrip(unity, file, $"sheet{i + 1}", (grids.TryGetValue(Path.GetFileName(file), out var g) ? g : null)));
            }
            catch (Exception e) when (e is not Xunit.Sdk.XunitException and not OperationCanceledException)
            {
                results.Add(new SheetResult(Path.GetFileName(file), "?", 0, "", "ERROR " + e.Message.Split('\n')[0]));
            }
            catch (Xunit.Sdk.XunitException e)
            {
                results.Add(new SheetResult(Path.GetFileName(file), results.Count > i ? results[i].Slicer : "?", 0, "", "FAIL " + e.Message.Replace('\n', ' ')));
            }
            output.WriteLine($"     -> {results[^1].Outcome}");
        }

        output.WriteLine("");
        output.WriteLine($"{"sheet",-44} {"slicer",-16} {"sprites",7}  edited          outcome");
        foreach (var r in results)
            output.WriteLine($"{Shorten(r.File, 44),-44} {r.Slicer,-16} {r.Sprites,7}  {r.Edited,-15} {r.Outcome}");
        Assert.All(results, r => Assert.True(r.Outcome is "PASS" || r.Outcome.StartsWith("NOT SLICEABLE") || r.Outcome.StartsWith("REFUSED"), $"{r.File}: {r.Outcome}"));
        Assert.Contains(results, r => r.Outcome == "PASS");
    }

    private async Task<SheetResult> RoundTrip(UnityEditorSession unity, string source, string name, (int Columns, int Rows)? grid)
    {
        var display = Path.GetFileName(source);
        var png = $"{SheetsDir}/{name}.png";
        var clip = $"{SheetsDir}/{name}.anim";
        var full = Path.Combine(unity.Project, png);
        File.Copy(source, full, overwrite: true);
        var args = new Dictionary<string, string> { ["png"] = png, ["clip"] = clip };

        // ---- slice: Unity, then Lightbox, then the grid the run was told -----
        var sliced = Parse(await unity.Eval(Path.Combine(Scripts, "SliceSheet.cs"), args));
        var (width, height) = (sliced.GetProperty("width").GetInt32(), sliced.GetProperty("height").GetInt32());
        var slicer = "Unity automatic";
        string? unsliceable = null;
        var figures = Content(full);
        var tried = new List<string>();
        GameSheetSlicePlan? lightboxPlan = null;
        if (Problem(Rects(sliced), width, height, figures) is { } unityProblem)
        {
            tried.Add($"Unity's Automatic: {Rects(sliced).Count} sprites, {unityProblem}");

            // ---- Lightbox's game-sheet slicer (Q309) ----------------------------------
            // Lightbox cuts the sheet and checks its own cut; the run judges it
            // again with its own checks, independent of the slicer's; the
            // "artist" confirms in the dialog, which writes the .meta; Unity then
            // reads the slicing exactly as written and only makes the clip.
            var plan = GameSheetSlice.Plan(unity.Project, png);
            using (var cut = GameSheetSlice.Picture(plan))
            if (cut is not null)
            {
                using var image = SKImage.FromBitmap(cut);
                using var data = image.Encode(SKEncodedImageFormat.Png, 100);
                var at = Path.Combine(UnitySliceReport.Folder(unity.Project),
                    $"{name}-{Shorten(Path.GetFileNameWithoutExtension(display), 40)}-lightbox-slicer.png");
                await File.WriteAllBytesAsync(at, data.ToArray());
                output.WriteLine($"     Lightbox slicer's picture: {at}");
            }
            output.WriteLine($"     Lightbox slicer: {GameSheetSlice.HowFound(plan.Slicing)}");
            foreach (var c in plan.Slicing.Checks) output.WriteLine($"       {(c.Passed ? "ok" : "NO")} {c.Check}: {c.Detail}");
            var lightbox = plan.Slicing.Cells.Select(c => (c.Rect.X, c.Rect.Y, W: c.Rect.Width, H: c.Rect.Height)).ToList();
            var problem = plan.CanWrite ? Problem(lightbox, width, height, figures) : plan.Refused;
            if (problem is null)
            {
                slicer = "Lightbox";
                lightboxPlan = plan;
                var metaBackups = Path.Combine(Path.GetTempPath(), "lightbox-e2e-slice-" + Guid.NewGuid().ToString("N"));
                var confirm = new GameSheetSliceDialog(unity.Project, png) { BackupDirectory = metaBackups };
                confirm.Show();
                try
                {
                    await confirm.Preview();
                    Assert.True(confirm.WriteButton.IsEnabled, confirm.PlanNoticeText.Text ?? confirm.StatusText.Text);
                    await confirm.WriteSlicing();
                    Assert.StartsWith($"Wrote {plan.Sprites.Count} sprites into {png}.meta.", confirm.StatusText.Text);
                }
                finally
                {
                    confirm.Close();
                    try { Directory.Delete(metaBackups, recursive: true); } catch (DirectoryNotFoundException) { }
                }
                args["mode"] = "keep";
                sliced = Parse(await unity.Eval(Path.Combine(Scripts, "SliceSheet.cs"), args));
                args.Remove("mode");
                // Unity holds the rects Lightbox wrote, every one, none moved.
                Assert.Equal(plan.Sprites.Select(s => (s.X, s.Y, s.Width, s.Height)).Order(),
                    Rects(sliced).Order());
            }
            else
            {
                tried.Add($"Lightbox: {lightbox.Count} sprites, {problem}");
                if (grid is { } g)
                {
                    // A grid is the artist's own statement of the layout: judged only
                    // for overlap and size, since a cell may hold a figure in pieces.
                    var cells = StripSlicer.Grid(width, height, g.Columns, g.Rows).Select(c => (c.X, c.Y, W: c.Width, H: c.Height)).ToList();
                    slicer = $"grid {g.Columns}x{g.Rows}";
                    problem = Problem(cells, width, height, null);
                    if (problem is not null) tried.Add($"grid {g.Columns}x{g.Rows}: {problem}");
                    else
                    {
                        // Lightbox counts rows down from the top; Unity counts them up.
                        args["rects"] = string.Join(";", cells.Select(c => $"{c.X},{height - c.Y - c.H},{c.W},{c.H}"));
                        sliced = Parse(await unity.Eval(Path.Combine(Scripts, "SliceSheet.cs"), args));
                    }
                }
                if (problem is not null)
                {
                    slicer = "none";
                    unsliceable = "NOT SLICEABLE: " + string.Join(" | ", tried) +
                                  (grid is null ? " | give a grid with --grid to test it anyway" : "");
                }
            }
            foreach (var t in tried) output.WriteLine("     rejected " + t);
        }
        var before = await Inspect(unity, png, clip, quiet: true);
        var count = before.Sprites.Count;
        output.WriteLine($"     {width}x{height}, sliced by {slicer} into {count} sprites");
        if (lightboxPlan is not null)
        {
            // Every pivot as Lightbox wrote it — on its row's foot baseline, below
            // the rect for a figure in the air — is the pivot Unity loaded.
            Assert.Equal(lightboxPlan.Sprites.Count, count);
            foreach (var s in lightboxPlan.Sprites)
            {
                var pivot = JsonSerializer.Deserialize<double[]>(before.Sprites.Single(u => u.Name == s.Name).Pivot)!;
                Assert.True(Math.Abs(pivot[0] - s.PivotX) < 1e-4 && Math.Abs(pivot[1] - s.PivotY) < 1e-4,
                    $"{s.Name}: Unity's pivot ({pivot[0]}, {pivot[1]}) is not the one written ({s.PivotX}, {s.PivotY})");
            }
        }
        var unitySprites = UnitySliceReport.Sprites(before.Sprites.Select(s => (s.Name, s.Rect, s.Pivot)));
        var picture = Path.Combine(UnitySliceReport.Folder(unity.Project),
            $"{name}-{Shorten(Path.GetFileNameWithoutExtension(display), 40)}.png");
        using (var original = Decode(full))
            UnitySliceReport.Write(picture, $"{display}  —  {width}x{height}, {count} sprites, sliced by {slicer}", original, null, unitySprites, null);
        output.WriteLine($"     slicing picture: {picture}");
        if (unsliceable is not null) return new SheetResult(display, slicer, count, "", unsliceable);

        var meta = await File.ReadAllBytesAsync(full + ".meta");
        var anim = await File.ReadAllBytesAsync(Path.Combine(unity.Project, clip));
        var pngBefore = await File.ReadAllBytesAsync(full);
        using var sheetBefore = Decode(full);

        // ---- Lightbox, through MCP -------------------------------------------------
        var vm = new MainViewModel();
        await vm.GameClips.Link(unity.Project);
        var pipe = $"lightbox-ipc-e2e-{Environment.ProcessId}-{name}";
        await using var server = new IpcServer(new IpcDocumentApi(vm), pipe);
        PipeBridge.PipeNameOverride = pipe;
        var ct = TestContext.Current.CancellationToken;

        var list = Parse(await LightboxTools.ListGameClips(ct));
        var listed = list.GetProperty("clips").EnumerateArray().SingleOrDefault(c => c.GetProperty("clip").GetString() == clip);
        Assert.True(listed.ValueKind == JsonValueKind.Object,
            $"list_game_clips does not list {clip}; unreadable: {list.GetProperty("unreadable")}");
        Assert.Equal(count, listed.GetProperty("length").GetInt32());
        Assert.Contains("\"opened\"", await LightboxTools.OpenGameClip(clip, ct));

        // The sprite in the middle of the clip, so the first and last are neighbours left alone.
        var frames = vm.Doc.GameSource!.Tracks[0].Frames;
        var frame = frames[frames.Count / 2];
        var edited = frame.Name!;
        var unityRect = JsonSerializer.Deserialize<double[]>(before.Sprites.Single(s => s.Name == edited).Rect)!;
        var cell = SKRectI.Create((int)unityRect[0], height - (int)unityRect[1] - (int)unityRect[3], (int)unityRect[2], (int)unityRect[3]);
        Assert.Equal([cell.Left, cell.Top, cell.Width, cell.Height], frame.Cell!);
        var (cx, cy) = (frame.CanvasOffset![0], frame.CanvasOffset[1]);
        var brush = Math.Max(2, Math.Min(cell.Width, cell.Height) / 8.0);
        var stroke = new[]
        {
            Stroke(brush, (cx + cell.Width * 0.3, cy + cell.Height * 0.5), (cx + cell.Width * 0.7, cy + cell.Height * 0.5)),
        };
        await LightboxTools.DrawStrokes(frame.Start, JsonSerializer.Serialize(stroke), ct);

        var preview = (await LightboxTools.PreviewWriteBack(ct)).ToList();
        var report = Parse(preview.OfType<TextContentBlock>().Single().Text);
        var statuses = report.GetProperty("sprites").EnumerateArray()
            .ToLookup(s => s.GetProperty("status").GetString(), s => s.GetProperty("name").GetString());
        var blocking = report.GetProperty("sprites").EnumerateArray()
            .Select(s => s.TryGetProperty("reason", out var r) ? r.GetString() ?? "" : "").FirstOrDefault(r => r.Contains("no transparency") || r.Contains("no alpha channel"));
        if (!report.GetProperty("canWrite").GetBoolean() && blocking is not null)
            return new SheetResult(display, slicer, count, edited, "REFUSED by design: " + blocking);
        Assert.True(report.GetProperty("canWrite").GetBoolean(), "preview blocks the write: " + string.Join("; ",
            report.GetProperty("sprites").EnumerateArray().Where(s => s.GetProperty("status").GetString() != "notDrawn")
                .Select(s => $"{s.GetProperty("name").GetString()} {s.GetProperty("status").GetString()}: {(s.TryGetProperty("reason", out var r) ? r.GetString() : "")}"))
            + (report.TryGetProperty("refused", out var refused) ? " refused: " + refused : ""));
        Assert.Equal([edited], statuses["ready"]);
        Assert.Equal(count - 1, statuses["notDrawn"].Count());
        Assert.Equal(pngBefore, await File.ReadAllBytesAsync(full));

        // ---- the artist writes back ------------------------------------------------
        var backups = Path.Combine(Path.GetTempPath(), "lightbox-e2e-backups-" + Guid.NewGuid().ToString("N"));
        var dialog = new GameWriteBackDialog(vm.Doc, vm.GameLinkRoot, vm.NoteGameSourceWritten) { BackupDirectory = backups };
        dialog.Show();
        try
        {
            await dialog.Preview();
            Assert.True(dialog.WriteButton.IsEnabled, dialog.StatusText.Text);
            await dialog.WriteBack();
            Assert.StartsWith($"Wrote {edited} into {png}.", dialog.StatusText.Text);
        }
        finally
        {
            dialog.Close();
            try { Directory.Delete(backups, recursive: true); } catch (DirectoryNotFoundException) { }
        }
        Assert.Equal(meta, await File.ReadAllBytesAsync(full + ".meta"));
        Assert.Equal(anim, await File.ReadAllBytesAsync(Path.Combine(unity.Project, clip)));
        using (var sheetAfter = Decode(full))
        {
            var moved = 0;
            for (var y = 0; y < sheetBefore.Height; y++)
            for (var x = 0; x < sheetBefore.Width; x++)
                if (!cell.Contains(x, y) && sheetBefore.GetPixel(x, y) != sheetAfter.GetPixel(x, y)) moved++;
            Assert.True(moved == 0, $"{moved} pixels outside {edited}'s cell changed in the PNG");
            Assert.Equal(new SKColor(255, 0, 255), sheetAfter.GetPixel(cell.Left + cell.Width / 2, cell.Top + cell.Height / 2));
        }

        // ---- back in Unity ------------------------------------------------------------
        await unity.Refresh();
        var after = await Inspect(unity, png, clip, quiet: true);
        Assert.Equal(before.Sprites.Select(s => (s.Name, s.Rect, s.Pivot)), after.Sprites.Select(s => (s.Name, s.Rect, s.Pivot)));
        Assert.Equal(before.Keys, after.Keys);
        var changed = before.Sprites.Zip(after.Sprites).Where(p => p.First.Hash != p.Second.Hash).Select(p => p.First.Name).ToList();
        Assert.Equal([edited], changed);
        Assert.True(after.Sprites.Single(s => s.Name == edited).Colours.TryGetProperty("#ff00ffff", out _), "Unity shows no ink");
        using (var original = Decode(source))   // the owner's file, untouched: the copy in the project is what was written
        using (var written = Decode(full))
            UnitySliceReport.Write(picture, $"{display}  —  {width}x{height}, {count} sprites, sliced by {slicer}; {edited} redrawn",
                original, written, UnitySliceReport.Sprites(after.Sprites.Select(s => (s.Name, s.Rect, s.Pivot))), edited);
        return new SheetResult(display, slicer, count, edited, "PASS");
    }

    /// <summary>
    /// Why a slicing is not one an artist could use, or null when it is. Four
    /// things make it wrong, each seen on a real sheet: one sprite (a sheet
    /// with nothing to cut on), a rect covering most of the sheet, two rects
    /// overlapping (cells that cannot be written without changing each other;
    /// a faint halo of near-transparent pixels joins figures for Unity's
    /// Automatic), and a slicing that disagrees with the figures on the sheet —
    /// a figure no rect holds, or one rect holding several.
    /// </summary>
    private static string? Problem(List<(int X, int Y, int W, int H)> rects, int width, int height, SheetContent? content)
    {
        if (rects.Count < 2) return $"{rects.Count} sprite";
        if (rects.Any(r => (double)r.W * r.H >= 0.5 * width * height)) return "a rect covers half the sheet";
        static bool Overlap((int X, int Y, int W, int H) a, (int X, int Y, int W, int H) b) =>
            a.X < b.X + b.W && b.X < a.X + a.W && a.Y < b.Y + b.H && b.Y < a.Y + a.H;
        var overlaps = rects.SelectMany((a, i) => rects.Skip(i + 1).Where(b => Overlap(a, b))).Count();
        if (overlaps > 0) return $"{overlaps} rects overlap another";
        if (content is null) return null;
        // Content no rect holds: a row or a figure the slicer never cut.
        var inside = new bool[width * height];
        foreach (var r in rects)
            for (var y = Math.Max(0, r.Y); y < Math.Min(height, r.Y + r.H); y++)
            for (var x = Math.Max(0, r.X); x < Math.Min(width, r.X + r.W); x++)
                inside[y * width + x] = true;
        var total = content.Occupied.Count(o => o);
        var outside = content.Occupied.Where((o, i) => o && !inside[i]).Count();
        // A rect holding several of the figures Lightbox's figure finder sees.
        static bool Holds((int X, int Y, int W, int H) r, Box f) =>
            f.X + f.Width / 2 >= r.X && f.X + f.Width / 2 < r.X + r.W && f.Y + f.Height / 2 >= r.Y && f.Y + f.Height / 2 < r.Y + r.H;
        var crowded = rects.Count(r => content.Figures.Count(f => Holds(r, f)) > 1);
        var problems = new List<string>();
        if (outside > 0.02 * total) problems.Add($"{100.0 * outside / total:0}% of the drawing is in no rect");
        if (crowded > 0) problems.Add($"{crowded} rect(s) hold several figures");
        return problems.Count == 0 ? null : string.Join(", ", problems);
    }

    private sealed record SheetContent(bool[] Occupied, List<Box> Figures);

    /// <summary>
    /// What is drawn on the sheet: content above Lightbox's alpha noise floor,
    /// and the figures its figure finder groups that content into. Used only
    /// to judge a slicing. Null for a sheet with no transparency, where every
    /// pixel is content and the judgement means nothing.
    /// </summary>
    private static SheetContent? Content(string path)
    {
        using var decoded = Decode(path);
        var occupied = StripSlicer.Occupancy(decoded.Bytes, decoded.Width, decoded.Height);
        if (occupied.Count(o => o) > 0.9 * occupied.Length) return null;
        return new SheetContent(occupied, FigureFinder.Figures(occupied, decoded.Width, decoded.Height));
    }

    private static List<(int X, int Y, int W, int H)> Rects(JsonElement sliced) =>
        sliced.GetProperty("rects").EnumerateArray()
            .Select(r => ((int)r[0].GetDouble(), (int)r[1].GetDouble(), (int)r[2].GetDouble(), (int)r[3].GetDouble())).ToList();

    private static Dictionary<string, (int Columns, int Rows)> Grids() =>
        (Environment.GetEnvironmentVariable("LIGHTBOX_UNITY_E2E_GRIDS") ?? "")
        .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(e => e.Split('='))
        .Where(kv => kv.Length == 2 && kv[1].Split('x') is [var c, var r] && int.TryParse(c, out _) && int.TryParse(r, out _))
        .ToDictionary(kv => kv[0], kv => (int.Parse(kv[1].Split('x')[0]), int.Parse(kv[1].Split('x')[1])), StringComparer.OrdinalIgnoreCase);

    private static string Shorten(string s, int n) => s.Length <= n ? s : s[..(n - 1)] + "…";
}
