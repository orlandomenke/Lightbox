using System.Text.Json;
using Avalonia.Headless.XUnit;
using Lightbox.App.Services;
using Lightbox.App.ViewModels;
using Lightbox.App.Views;
using Lightbox.Core.Documents;
using Lightbox.Import.Unity;
using static Lightbox.App.Tests.GameLinkGrowTests;

namespace Lightbox.App.Tests;

/// <summary>
/// A sheet that starts empty and grows (Q315), against a real Unity: <i>New
/// game clip</i>, then write-backs of 1, 3 and 5 frames, the last with a
/// changed hold. After every refresh Unity must hold the right number of
/// sprites, every earlier sprite with its file id, spriteID, rect, pivot and
/// pixels, the clip's keys and what it plays, and a prefab's SpriteRenderer
/// pointing at the first sprite must still find it. Local-only, like the rest of this class.
/// </summary>
public partial class UnityLinkEndToEndTests
{
    private const string GrowFolder = "Assets/LightboxE2EGrow";
    private const string GrowSheet = GrowFolder + "/Walk.png";
    private const string GrowClip = GrowFolder + "/Walk.anim";
    private const string GrowPrefab = GrowFolder + "/Holder.prefab";

    [AvaloniaFact(Timeout = 30 * 60 * 1000)]
    public async Task ASheetStartedEmptyGrowsInUnityAndNoEarlierSpriteMoves()
    {
        var (unity, skip) = await UnityEditorSession.Find(output.WriteLine);
        if (unity is null) Assert.Skip(skip!);
        await using var session = unity;
        await unity.Start();

        // ---- 1. An empty folder in the game -------------------------------------
        // The fixture is the test's own (Start refuses a folder without its marker).
        var dir = Path.Combine(unity.Project, "Assets", "LightboxE2EGrow");
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        File.Delete(dir + ".meta");
        await unity.Refresh();
        Directory.CreateDirectory(dir);
        await unity.Refresh();

        // ---- 2. New game clip, through the docker's door ----------------------------
        var vm = new MainViewModel();
        await vm.GameClips.Link(unity.Project);
        // 1024 px cells: two to a row, so 3 frames add a row on top and 5 another.
        var made = await vm.GameClips.CreateClip(new NewGameClipRequest(GrowFolder,
            new UnityNewClipSpec("Walk", 1024, 32, 12, Loop: true, PivotX: 0.5, PivotY: 0)));
        output.WriteLine("Created: " + string.Join(", ", made.Created));
        var doc = vm.Doc;
        Assert.Same(made.Doc, doc);
        await unity.Refresh();
        var empty = await InspectGrow(unity);
        Assert.Empty(empty.Sprites);
        Assert.Equal((1024, 32), (empty.Width, empty.Height));
        Assert.Equal([""], empty.Keys);
        Assert.True(empty.Loop);
        Assert.Equal(12, empty.FrameRate, 3);

        // ---- 3. One frame --------------------------------------------------------
        Ink(doc, 0, 0);
        await WriteBackGrown(vm, "Added Walk_0");
        await unity.Refresh();
        var one = await InspectGrow(unity);
        var walk0 = Assert.Single(one.Sprites);
        Assert.Equal(("Walk_0", "[0,0,1024,32]", "[0.5,0]"), (walk0.Name, walk0.Rect, walk0.Pivot));
        Assert.Equal((1024, 32), (one.Width, one.Height));
        Assert.Equal(["Walk_0"], one.Keys);
        Assert.Equal(["Walk_0"], one.Sampled);
        Assert.Equal(empty.Guid, one.Guid);

        // A prefab holds sprite 0, the way a game would.
        output.WriteLine("Unity: " + await unity.Eval(Path.Combine(Scripts, "ReferenceSprite.cs"),
            new Dictionary<string, string> { ["png"] = GrowSheet, ["sprite"] = "Walk_0", ["prefab"] = GrowPrefab }));

        // ---- 4. Three frames, one held for two -------------------------------------
        Ink(doc, AddDrawing(doc, hold: 2), 1);
        Ink(doc, AddDrawing(doc), 2);
        await WriteBackGrown(vm, "Added Walk_1, Walk_2");
        await unity.Refresh();
        var three = await InspectGrow(unity);
        Assert.Equal(["Walk_0", "Walk_1", "Walk_2"], three.Sprites.Select(s => s.Name));
        Assert.Equal((2048, 64), (three.Width, three.Height));
        Assert.Equal("[0,32,1024,32]", three.Sprites[2].Rect);   // the new row is on top
        Unchanged(one, three);
        Assert.Equal(["Walk_0", "Walk_1", "Walk_2"], three.Keys);
        Assert.Equal([0, 1, 3], three.Times.Select(t => (int)Math.Round(t * 12)));
        Assert.Equal(["Walk_0", "Walk_1", "Walk_1", "Walk_2"], three.Sampled);
        Assert.Equal(("Walk_0", walk0.FileId), (three.Held, three.HeldFileId));

        // ---- 5. Five frames, and the first one now held for two -------------------
        Ink(doc, AddDrawing(doc), 3);
        Ink(doc, AddDrawing(doc, hold: 3), 4);
        var layer = doc.Scene.Layers.First(l => l.Id == doc.GameSource!.Tracks[0].DrawingLayerId);
        layer.Cels.Insert(1, new Cel());
        doc.Scene.FrameCount++;
        await WriteBackGrown(vm, "Added Walk_3, Walk_4");
        await unity.Refresh();
        var five = await InspectGrow(unity);
        Assert.Equal(["Walk_0", "Walk_1", "Walk_2", "Walk_3", "Walk_4"], five.Sprites.Select(s => s.Name));
        Assert.Equal((2048, 96), (five.Width, five.Height));
        Unchanged(three, five);
        Assert.Equal(["Walk_0", "Walk_1", "Walk_2", "Walk_3", "Walk_4"], five.Keys);
        Assert.Equal([0, 2, 4, 5, 6], five.Times.Select(t => (int)Math.Round(t * 12)));
        Assert.All(five.Times.Zip(new[] { 0, 2, 4, 5, 6 }), p => Assert.True(Math.Abs(p.First - p.Second / 12.0) < 1e-5, $"key at {p.First}"));
        Assert.Equal(9 / 12.0, five.Length, 5);
        Assert.Equal(["Walk_0", "Walk_0", "Walk_1", "Walk_1", "Walk_2", "Walk_3", "Walk_4", "Walk_4", "Walk_4"], five.Sampled);
        Assert.Equal(("Walk_0", walk0.FileId), (five.Held, five.HeldFileId));
        Assert.Equal(empty.Guid, five.Guid);
        Assert.Equal(5, five.Sprites.Select(s => s.FileId).Distinct().Count());
        Assert.All(five.Sprites, s => Assert.InRange(long.Parse(s.FileId, System.Globalization.CultureInfo.InvariantCulture), int.MinValue, int.MaxValue));
    }

    /// <summary>Every sprite <paramref name="before"/> had, exactly as it was: ids, rect, pivot and pixels as Unity holds them.</summary>
    private static void Unchanged(GrowState before, GrowState after)
    {
        foreach (var b in before.Sprites)
        {
            var a = after.Sprites.Single(s => s.Name == b.Name);
            Assert.Equal(b, a);
        }
    }

    /// <summary>The artist's write-back: the dialog previews, says what is new, and writes.</summary>
    private async Task WriteBackGrown(MainViewModel vm, string said)
    {
        var backups = Path.Combine(Path.GetTempPath(), "lightbox-e2e-grow-" + Guid.NewGuid().ToString("N"));
        var dialog = new GameWriteBackDialog(vm.Doc, vm.GameLinkRoot, vm.NoteGameSourceWritten) { BackupDirectory = backups };
        dialog.Show();
        try
        {
            await dialog.Preview();
            output.WriteLine("Preview: " + dialog.StatusText.Text);
            Assert.True(dialog.WriteButton.IsEnabled, dialog.StatusText.Text);
            Assert.Contains(dialog.Rows, r => r.Status == "New sprite");
            await dialog.WriteBack();
            output.WriteLine("Write back: " + dialog.StatusText.Text);
            Assert.Contains(said, dialog.StatusText.Text);
        }
        finally
        {
            dialog.Close();
            try { Directory.Delete(backups, recursive: true); } catch (DirectoryNotFoundException) { }
        }
    }

    private sealed record GrowSprite(string Name, string FileId, string SpriteId, string Rect, string Pivot, string Hash);

    private sealed record GrowState(int Width, int Height, string Guid, List<GrowSprite> Sprites, List<string?> Keys, List<double> Times,
        double Length, double FrameRate, bool Loop, List<string?> Sampled, string Held, string HeldFileId);

    private async Task<GrowState> InspectGrow(UnityEditorSession unity)
    {
        var raw = Parse(await unity.Eval(Path.Combine(Scripts, "InspectGrow.cs"),
            new Dictionary<string, string> { ["png"] = GrowSheet, ["clip"] = GrowClip, ["prefab"] = GrowPrefab }));
        output.WriteLine("Unity sees: " + raw);
        var t = raw.GetProperty("texture");
        return new GrowState(
            t.GetProperty("width").GetInt32(), t.GetProperty("height").GetInt32(), t.GetProperty("guid").GetString()!,
            raw.GetProperty("sprites").EnumerateArray().Select(s => new GrowSprite(
                s.GetProperty("name").GetString()!, s.GetProperty("fileId").GetString()!, s.GetProperty("spriteID").GetString()!,
                Compact(s.GetProperty("rect")), Compact(s.GetProperty("pivot")), s.GetProperty("hash").GetString()!)).ToList(),
            raw.GetProperty("keys").EnumerateArray().Select(k => k.GetProperty("sprite").GetString()).ToList(),
            raw.GetProperty("keys").EnumerateArray().Select(k => k.GetProperty("time").GetDouble()).ToList(),
            raw.GetProperty("length").GetDouble(), raw.GetProperty("frameRate").GetDouble(), raw.GetProperty("loop").GetBoolean(),
            raw.GetProperty("sampled").EnumerateArray().Select(s => s.GetString()).ToList(),
            raw.GetProperty("held").GetString()!, raw.GetProperty("heldFileId").GetString()!);
    }

    private static string Compact(JsonElement e) => "[" + string.Join(",", e.EnumerateArray().Select(v => v.GetRawText())) + "]";
}
