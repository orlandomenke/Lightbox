using System.Text.Json;
using Avalonia.Headless.XUnit;
using Lightbox.App.Services;
using Lightbox.App.ViewModels;
using Lightbox.App.Views;
using Lightbox.Mcp;
using ModelContextProtocol.Protocol;

namespace Lightbox.App.Tests;

/// <summary>
/// Timing round trip (Q311 stage 1): a hold lengthened and two drawings swapped
/// with the timeline's own commands reach the clip Unity plays, and nothing
/// else in the game moves. Local-only, like the rest of this class.
/// </summary>
public partial class UnityLinkEndToEndTests
{
    [AvaloniaFact(Timeout = 30 * 60 * 1000)]
    public async Task AHoldAndASwapReachTheClipUnityPlaysAndNothingElseMoves()
    {
        var (unity, skip) = await UnityEditorSession.Find(output.WriteLine);
        if (unity is null) Assert.Skip(skip!);
        await using var session = unity;

        // ---- 1. Unity makes the game ------------------------------------------
        await unity.Start();
        output.WriteLine("Unity: " + await unity.Eval(Path.Combine(Scripts, "MakeFixture.cs")));
        var before = await InspectTiming(unity);
        Assert.Equal(["Hero_0", "Hero_1", "Hero_2", "Hero_3"], before.Keys);
        Assert.Equal(["Hero_0", "Hero_1", "Hero_2", "Hero_3"], before.Sampled);
        var dir = Path.Combine(unity.Project, "Assets", "LightboxE2E");
        var (png, meta, anim) = (Path.Combine(dir, "Hero.png"), Path.Combine(dir, "Hero.png.meta"), Path.Combine(dir, "Run.anim"));
        var pngBefore = await File.ReadAllBytesAsync(png);
        var metaBefore = await File.ReadAllBytesAsync(meta);
        var animBefore = await File.ReadAllBytesAsync(anim);

        // ---- 2. Open the clip, and retime it with the timeline's commands --------
        var vm = new MainViewModel();
        await vm.GameClips.Link(unity.Project);
        var pipe = $"lightbox-ipc-e2e-t-{Environment.ProcessId}";
        await using var server = new IpcServer(new IpcDocumentApi(vm), pipe);
        PipeBridge.PipeNameOverride = pipe;
        var ct = TestContext.Current.CancellationToken;
        Assert.Equal("Run", Parse(await LightboxTools.OpenGameClip(Clip, ct)).GetProperty("opened").GetString());

        var layer = vm.Doc.GameSource!.Tracks[0].DrawingLayerId!;
        var editor = vm.PanelEditor;
        editor.ExtendExposure(layer, 1);   // Hero_1 held for two frames: [0, 1, -, 2, 3]
        editor.MoveCel(layer, 3, 5);       // Hero_2 to the end:          [0, 1, -, -, 3, 2]
        editor.MoveCel(layer, 4, 3);       // Hero_3 into its place:      [0, 1, -, 3, -, 2]
        editor.ReduceExposure(layer, 3);   // and its hold back to one:   [0, 1, -, 3, 2]
        // The scene stays six frames long, so Hero_2 holds for the last two —
        // what Lightbox plays, and so what the clip must play.

        // ---- 3. The preview says what the timing becomes, and writes nothing -----
        var preview = (await LightboxTools.PreviewWriteBack(ct)).ToList();
        var report = Parse(preview.OfType<TextContentBlock>().Single().Text);
        output.WriteLine("preview_write_back: " + report);
        Assert.True(report.GetProperty("canWrite").GetBoolean());
        var timing = report.GetProperty("timing");
        Assert.Equal("ready", timing.GetProperty("status").GetString());
        Assert.Equal(["Hero_0", "Hero_1", "Hero_3", "Hero_2"],
            timing.GetProperty("after").EnumerateArray().Select(e => e.GetProperty("sprite").GetString()));
        Assert.All(report.GetProperty("sprites").EnumerateArray(), s => Assert.Equal("notDrawn", s.GetProperty("status").GetString()));
        Assert.Equal(animBefore, await File.ReadAllBytesAsync(anim));

        // ---- 4. The artist writes back ------------------------------------------
        var backups = Path.Combine(Path.GetTempPath(), "lightbox-e2e-backups-" + Guid.NewGuid().ToString("N"));
        var dialog = new GameWriteBackDialog(vm.Doc, vm.GameLinkRoot, vm.NoteGameSourceWritten) { BackupDirectory = backups };
        dialog.Show();
        try
        {
            await dialog.Preview();
            output.WriteLine("Dialog timing: " + dialog.TimingText.Text);
            Assert.True(dialog.WriteButton.IsEnabled, dialog.StatusText.Text);
            await dialog.WriteBack();
            output.WriteLine("Write back: " + dialog.StatusText.Text);
            Assert.StartsWith($"Wrote the timing into {Clip}.", dialog.StatusText.Text);
            Assert.False(dialog.TimingPanel.IsVisible);   // the next preview has nothing left to write
            var backup = Directory.GetFiles(backups, "Run.anim", SearchOption.AllDirectories).Single();
            Assert.Equal(animBefore, await File.ReadAllBytesAsync(backup));
        }
        finally
        {
            dialog.Close();
            try { Directory.Delete(backups, recursive: true); } catch (DirectoryNotFoundException) { }
        }
        output.WriteLine("Run.anim now:\n" + await File.ReadAllTextAsync(anim));
        Assert.Equal(pngBefore, await File.ReadAllBytesAsync(png));
        Assert.Equal(metaBefore, await File.ReadAllBytesAsync(meta));

        // ---- 5. Unity reimports and plays the new timing --------------------------
        await unity.Refresh();
        var after = await InspectTiming(unity);
        Assert.Equal(["Hero_0", "Hero_1", "Hero_3", "Hero_2"], after.Keys);
        Assert.Equal([0, 1, 3, 4], after.Times.Select(t => (int)Math.Round(t * 12)));
        Assert.All(after.Times.Zip(new[] { 0, 1, 3, 4 }), p => Assert.True(Math.Abs(p.First - p.Second / 12.0) < 1e-5, $"key at {p.First}"));
        Assert.Equal(6 / 12.0, after.Length, 5);
        Assert.Equal(["Hero_0", "Hero_1", "Hero_1", "Hero_3", "Hero_2", "Hero_2"], after.Sampled);
        // The sprites themselves did not move: slicing, pivots and pixels as Unity holds them.
        Assert.Equal(before.State.Texture, after.State.Texture);
        foreach (var (b, a) in before.State.Sprites.Zip(after.State.Sprites))
        {
            Assert.Equal(b.Name, a.Name);
            Assert.Equal(b.Rect, a.Rect);
            Assert.Equal(b.Pivot, a.Pivot);
            Assert.Equal(b.Hash, a.Hash);
        }
    }

    private sealed record TimingState(UnityState State, List<string?> Keys, List<double> Times, double Length, List<string?> Sampled);

    private async Task<TimingState> InspectTiming(UnityEditorSession unity)
    {
        var raw = Parse(await unity.Eval(Path.Combine(Scripts, "Inspect.cs"),
            new Dictionary<string, string> { ["png"] = "Assets/LightboxE2E/Hero.png", ["clip"] = Clip }));
        output.WriteLine("Unity sees: " + raw);
        var state = new UnityState(
            raw.GetProperty("texture").GetRawText(),
            raw.GetProperty("sprites").EnumerateArray().Select(s => new SpriteState(
                s.GetProperty("name").GetString()!, s.GetProperty("rect").GetRawText(), s.GetProperty("pivot").GetRawText(),
                s.GetProperty("hash").GetString()!, s.GetProperty("colours").Clone())).ToList(),
            raw.GetProperty("keys").EnumerateArray().Select(k => k.GetProperty("sprite").GetString()).ToList());
        return new TimingState(state, state.Keys,
            raw.GetProperty("keys").EnumerateArray().Select(k => k.GetProperty("time").GetDouble()).ToList(),
            raw.GetProperty("length").GetDouble(),
            raw.GetProperty("sampled").EnumerateArray().Select(s => s.GetString()).ToList());
    }
}
