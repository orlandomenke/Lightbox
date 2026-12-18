using System.Text.Json;
using Avalonia.Headless.XUnit;
using Lightbox.App.Services;
using Lightbox.App.ViewModels;
using Lightbox.App.Views;
using Lightbox.Mcp;
using ModelContextProtocol.Protocol;
using SkiaSharp;

namespace Lightbox.App.Tests;

/// <summary>
/// The Unity link's whole round trip, against a real Unity Editor: Unity makes
/// a sliced sprite sheet and a clip; an agent finds, opens, draws on and
/// previews it through Lightbox's MCP tools; the artist's write-back puts the
/// drawing into the sheet; and Unity, reimporting, shows the new pixels in
/// that sprite and nothing else changed.
/// </summary>
/// <remarks>
/// <para>
/// <b>Local-only.</b> It needs a Unity 6.5+ Editor, a licence and Unity's CLI,
/// so it skips unless <c>LIGHTBOX_UNITY_E2E=1</c> — CI never sets it. Run it
/// with <c>python3 scripts/unity_e2e.py</c>; docs/DESIGN-unity-link.md says what
/// it proves and what it does not.
/// </para>
/// <para>
/// <b>Only the doors an agent and an artist have.</b> The link is made with the
/// Game clips docker's own <c>Link</c>; the agent's half goes through the MCP
/// tool methods over a private pipe to a real <see cref="IpcServer"/>; the
/// write is the <i>Write back to game</i> dialog's own preview and write. No
/// tool gains a folder argument and none gains a write.
/// </para>
/// </remarks>
[Trait("Category", "UnityE2E")]
public partial class UnityLinkEndToEndTests(ITestOutputHelper output) : BrushStateIsolated
{
    private const string Clip = "Assets/LightboxE2E/Run.anim";
    private const string Edited = "Hero_2";

    private static readonly string Scripts = Path.Combine(AppContext.BaseDirectory, "UnityE2E");

    [AvaloniaFact(Timeout = 30 * 60 * 1000)]
    public async Task ARedrawnSpriteReachesTheTextureUnityLoadsAndNothingElseMoves()
    {
        var (unity, skip) = await UnityEditorSession.Find(output.WriteLine);
        if (unity is null) Assert.Skip(skip!);
        await using var session = unity;

        // ---- 1. Unity makes the game, by CLI --------------------------------
        await unity.Start();
        output.WriteLine("Unity: " + await unity.Eval(Path.Combine(Scripts, "MakeFixture.cs")));
        var before = await Inspect(unity);
        Assert.Equal(["Hero_0", "Hero_1", "Hero_2", "Hero_3"], before.Sprites.Select(s => s.Name));
        Assert.Equal(["Hero_0", "Hero_1", "Hero_2", "Hero_3"], before.Keys);
        var meta = Path.Combine(unity.Project, "Assets", "LightboxE2E", "Hero.png.meta");
        var anim = Path.Combine(unity.Project, "Assets", "LightboxE2E", "Run.anim");
        var png = Path.Combine(unity.Project, "Assets", "LightboxE2E", "Hero.png");
        using var sheetBefore = Decode(png);
        var pngBefore = await File.ReadAllBytesAsync(png);
        // The tell-tales MakeFixture planted: a transparent pixel that keeps a
        // colour and a half-transparent one. Were they missing (an encoder that
        // normalised them), the pixel comparison below could not catch a write
        // that premultiplied or wiped them.
        Assert.Contains(Pixels(sheetBefore), c => c.Alpha == 0 && c.Red != 0);
        Assert.Contains(Pixels(sheetBefore), c => c.Alpha == 128);
        // Where Hero_2 is in the PNG, worked out from Unity's own rect (rows
        // counted up) rather than from anything Lightbox recorded.
        var unityRect = JsonSerializer.Deserialize<int[]>(before.Sprites.Single(s => s.Name == Edited).Rect)!;
        var cell = SKRectI.Create(unityRect[0], sheetBefore.Height - unityRect[1] - unityRect[3], unityRect[2], unityRect[3]);
        var metaBefore = await File.ReadAllBytesAsync(meta);
        var animBefore = await File.ReadAllBytesAsync(anim);

        // ---- 2. The artist links the game; the agent works through MCP ------
        var vm = new MainViewModel();
        await vm.GameClips.Link(unity.Project);   // the docker's Link button
        Assert.Equal(unity.Project, vm.GameLinkRoot);
        var pipe = $"lightbox-ipc-e2e-{Environment.ProcessId}";
        await using var server = new IpcServer(new IpcDocumentApi(vm), pipe);
        PipeBridge.PipeNameOverride = pipe;   // never the artist's own Lightbox (async-local: this test only)
        var ct = TestContext.Current.CancellationToken;

        var list = Parse(await LightboxTools.ListGameClips(ct));
        output.WriteLine("list_game_clips: " + list);
        Assert.Equal(Path.GetFileName(unity.Project), list.GetProperty("game").GetString());   // --project may name another fixture
        var run = list.GetProperty("clips").EnumerateArray().Single(c => c.GetProperty("clip").GetString() == Clip);
        Assert.Equal(12, run.GetProperty("fps").GetDouble());
        Assert.Equal(4, run.GetProperty("length").GetInt32());
        Assert.Empty(list.GetProperty("unreadable").EnumerateArray());

        var opened = Parse(await LightboxTools.OpenGameClip(Clip, ct));
        output.WriteLine("open_game_clip: " + opened);
        Assert.Equal("Run", opened.GetProperty("opened").GetString());

        // Where Hero_2 sits on the canvas, and on which frame. No tool tells an
        // agent this yet, so the test reads the import's own record: the one
        // door here an agent does not have (see the design doc).
        var frame = vm.Doc.GameSource!.Tracks[0].Frames.Single(f => f.Name == Edited);
        Assert.Equal([0.25, 0.125], frame.Pivot!);
        Assert.Equal([cell.Left, cell.Top, cell.Width, cell.Height], frame.Cell!);
        var (cx, cy) = (frame.CanvasOffset![0], frame.CanvasOffset[1]);
        // A bar across the middle and a dot near the top-left corner: a cell
        // written flipped or mirrored moves the dot.
        var stroke = new[]
        {
            Stroke(4, (cx + 6, cy + 14), (cx + 26, cy + 14)),
            Stroke(2, (cx + 4, cy + 4), (cx + 6, cy + 4)),
        };
        var drawn = await LightboxTools.DrawStrokes(frame.Start, JsonSerializer.Serialize(stroke), ct);
        output.WriteLine("draw_strokes: " + drawn);

        var preview = (await LightboxTools.PreviewWriteBack(ct)).ToList();
        var report = Parse(preview.OfType<TextContentBlock>().Single().Text);
        output.WriteLine("preview_write_back: " + report);
        Assert.True(report.GetProperty("canWrite").GetBoolean());
        var statuses = report.GetProperty("sprites").EnumerateArray()
            .ToDictionary(s => s.GetProperty("name").GetString()!, s => s.GetProperty("status").GetString());
        Assert.Equal(new Dictionary<string, string?>
        {
            ["Hero_0"] = "notDrawn", ["Hero_1"] = "notDrawn", [Edited] = "ready", ["Hero_3"] = "notDrawn",
        }, statuses);
        Assert.Equal([2], report.GetProperty("sprites").EnumerateArray().Single(s => s.GetProperty("name").GetString() == Edited)
            .GetProperty("frames").EnumerateArray().Select(f => f.GetInt32()));   // 0-based, as draw_strokes takes them
        Assert.Equal([Edited], report.GetProperty("pictured").EnumerateArray().Select(r => r.GetProperty("name").GetString()));
        // The picture travels once, as the image block, never again as base64 text.
        Assert.DoesNotContain("pngBase64", preview.OfType<TextContentBlock>().Single().Text);
        // The picture: one row, the game's cell left and the redraw right.
        using (var picture = SKBitmap.Decode(Convert.FromBase64String(System.Text.Encoding.UTF8.GetString(
                   preview.OfType<ImageContentBlock>().Single().Data.Span))))
        {
            Assert.Equal(IpcDocumentApi.Gap + 2 * (IpcDocumentApi.CellSide + IpcDocumentApi.Gap), picture.Width);
            Assert.Equal(IpcDocumentApi.Gap + 1 * (IpcDocumentApi.CellSide + IpcDocumentApi.Gap), picture.Height);
            var left = Colours(picture, 0, picture.Width / 2);
            var right = Colours(picture, picture.Width / 2, picture.Width);
            Assert.DoesNotContain(new SKColor(255, 0, 255), left);
            Assert.Contains(Blue, left);
            Assert.Contains(new SKColor(255, 0, 255), right);
            Assert.DoesNotContain(Blue, right);   // the redraw replaces the cell; it does not add to it
        }
        // Previewing wrote nothing.
        Assert.Equal(pngBefore, await File.ReadAllBytesAsync(png));
        Assert.Equal(metaBefore, await File.ReadAllBytesAsync(meta));
        Assert.Equal(animBefore, await File.ReadAllBytesAsync(anim));

        // ---- 3. The artist writes back: File > Write back to game -----------
        Assert.True(vm.CanWriteBackToGame);
        var backups = Path.Combine(Path.GetTempPath(), "lightbox-e2e-backups-" + Guid.NewGuid().ToString("N"));
        var dialog = new GameWriteBackDialog(vm.Doc, vm.GameLinkRoot, vm.NoteGameSourceWritten) { BackupDirectory = backups };
        dialog.Show();
        try
        {
            await dialog.Preview();
            Assert.True(dialog.WriteButton.IsEnabled, dialog.StatusText.Text);
            await dialog.WriteBack();   // what the button's click does
            output.WriteLine("Write back: " + dialog.StatusText.Text);
            Assert.StartsWith($"Wrote {Edited} into Assets/LightboxE2E/Hero.png.", dialog.StatusText.Text);
            // The live link (Q321): the dialog's own UnityCliEditorLink found this
            // Editor through Unity's CLI and ran Assets/Refresh in it.
            Assert.Contains(UnityRefresh.Done.Said!, dialog.StatusText.Text);
            // The artist's way back: the original, byte for byte, in the backup folder.
            var backup = Directory.GetFiles(backups, "Hero.png", SearchOption.AllDirectories).Single();
            Assert.Equal(pngBefore, await File.ReadAllBytesAsync(backup));
        }
        finally
        {
            dialog.Close();
            try { Directory.Delete(backups, recursive: true); } catch (DirectoryNotFoundException) { }
        }

        // The slicing, the pivots and the clip are Unity's files, and are not
        // Lightbox's to touch: byte for byte as Unity wrote them.
        Assert.Equal(metaBefore, await File.ReadAllBytesAsync(meta));
        Assert.Equal(animBefore, await File.ReadAllBytesAsync(anim));
        // And in the sheet itself, every pixel outside the redrawn cell is the
        // one Unity wrote, colour and alpha, transparent pixels included.
        using (var sheetAfter = Decode(png))
        {
            var moved = 0;
            for (var y = 0; y < sheetBefore.Height; y++)
            for (var x = 0; x < sheetBefore.Width; x++)
                if (!cell.Contains(x, y) && sheetBefore.GetPixel(x, y) != sheetAfter.GetPixel(x, y)) moved++;
            Assert.Equal(0, moved);
            // And inside it, the drawing landed where it was drawn: the bar on
            // row 14, the dot top-left, nothing where a flip or mirror puts it.
            SKColor At(int x, int y) => sheetAfter.GetPixel(cell.Left + x, cell.Top + y);
            Assert.Equal(new SKColor(255, 0, 255), At(16, 14));
            Assert.Equal(0, At(16, 4).Alpha);
            Assert.Equal(0, At(16, 24).Alpha);
            Assert.True(At(5, 4).Alpha > 0, $"no dot at the top-left: {At(5, 4)}");
            Assert.Equal(0, At(26, 4).Alpha);   // where a mirror would put it
            Assert.Equal(0, At(5, 27).Alpha);   // where a flip would put it
            // The game's figure is gone from the cell: a redraw replaces it.
            Assert.DoesNotContain(Blue, Enumerable.Range(0, cell.Width)
                .SelectMany(x => Enumerable.Range(0, cell.Height).Select(y => At(x, y))));
        }

        // ---- 4. Back in Unity: no refresh of the test's own here. What Unity
        // holds now is what the write-back's refresh made it import.

        var after = await Inspect(unity);
        foreach (var (b, a) in before.Sprites.Zip(after.Sprites))
        {
            output.WriteLine($"{a.Name}: {b.Hash} -> {a.Hash}  {a.Colours}");
            Assert.Equal(b.Name, a.Name);
            Assert.Equal(b.Rect, a.Rect);     // slicing, as Unity's importer holds it
            Assert.Equal(b.Pivot, a.Pivot);   // pivot, likewise
            if (a.Name == Edited)
            {
                Assert.NotEqual(b.Hash, a.Hash);
                Assert.True(a.Colours.TryGetProperty("#ff00ffff", out var ink) && ink.GetInt32() > 0,
                    $"Unity's {Edited} has no ink: {a.Colours}");
                Assert.False(a.Colours.TryGetProperty("#3c5adcff", out _), $"Unity's {Edited} still shows the old figure: {a.Colours}");
            }
            else Assert.Equal(b.Hash, a.Hash);
        }
        Assert.Equal(before.Keys, after.Keys);
        Assert.Equal(before.Texture, after.Texture);
    }

    /// <summary>Hero_2's figure as Unity drew it.</summary>
    private static readonly SKColor Blue = new(60, 90, 220);

    private static object Stroke(double size, (double X, double Y) from, (double X, double Y) to) => new
    {
        tool = "brush", color = "#ff00ff", size, hardness = 1.0, opacity = 1.0, label = "e2e-mark",
        points = new[] { new { x = from.X, y = from.Y, pressure = 1.0 }, new { x = to.X, y = to.Y, pressure = 1.0 } },
    };

    private static IEnumerable<SKColor> Pixels(SKBitmap bmp) =>
        Enumerable.Range(0, bmp.Width).SelectMany(x => Enumerable.Range(0, bmp.Height).Select(y => bmp.GetPixel(x, y)));

    private sealed record SpriteState(string Name, string Rect, string Pivot, string Hash, JsonElement Colours);

    private sealed record UnityState(string Texture, List<SpriteState> Sprites, List<string?> Keys);

    private async Task<UnityState> Inspect(UnityEditorSession unity,
        string png = "Assets/LightboxE2E/Hero.png", string clip = Clip, bool quiet = false)
    {
        var json = Parse(await unity.Eval(Path.Combine(Scripts, "Inspect.cs"), new Dictionary<string, string> { ["png"] = png, ["clip"] = clip }));
        if (!quiet) output.WriteLine("Unity sees: " + json);
        return new UnityState(
            json.GetProperty("texture").GetRawText(),
            json.GetProperty("sprites").EnumerateArray().Select(s => new SpriteState(
                s.GetProperty("name").GetString()!, s.GetProperty("rect").GetRawText(), s.GetProperty("pivot").GetRawText(),
                s.GetProperty("hash").GetString()!, s.GetProperty("colours").Clone())).ToList(),
            json.GetProperty("keys").EnumerateArray().Select(k => k.GetProperty("sprite").GetString()).ToList());
    }

    /// <summary>A PNG as stored: unpremultiplied, so a transparent pixel keeps its colour.</summary>
    private static SKBitmap Decode(string path)
    {
        using var codec = SKCodec.Create(path);
        var info = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        var bmp = new SKBitmap(info);
        Assert.Equal(SKCodecResult.Success, codec.GetPixels(info, bmp.GetPixels()));
        return bmp;
    }

    private static JsonElement Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    private static HashSet<SKColor> Colours(SKBitmap bmp, int x0, int x1) =>
        Enumerable.Range(x0, x1 - x0).SelectMany(x => Enumerable.Range(0, bmp.Height).Select(y => bmp.GetPixel(x, y))).ToHashSet();
}
