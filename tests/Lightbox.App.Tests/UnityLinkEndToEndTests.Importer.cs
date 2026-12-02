using System.Text.Json;
using Avalonia.Headless.XUnit;
using Lightbox.App.Services;
using Lightbox.Core.Documents;

namespace Lightbox.App.Tests;

public partial class UnityLinkEndToEndTests
{
    private const string ImportDir = "Assets/LightboxE2EImport";

    /// <summary>
    /// B511, against a real Editor: the importer <b>Export for a game engine</b>
    /// ships beside a Unity sheet, run on a twelve-frame export and then again
    /// on a re-export with one frame redrawn — which is how an artist iterates.
    /// </summary>
    /// <remarks>
    /// Twelve frames because the sprite names are unpadded: <c>_10</c> sorts
    /// before <c>_2</c>. A prefab holds <c>Walker_5</c> between the two imports,
    /// standing in for every scene and prefab in a game that uses the sheet.
    /// </remarks>
    [AvaloniaFact(Timeout = 30 * 60 * 1000)]
    public async Task TheShippedImporterKeepsOrderAndIdentityAcrossAReimport()
    {
        var (unity, skip) = await UnityEditorSession.Find(output.WriteLine);
        if (unity is null) Assert.Skip(skip!);
        await using var session = unity;
        await unity.Start();

        await unity.EvalCode($"UnityEditor.AssetDatabase.DeleteAsset(\"{ImportDir}\"); System.IO.Directory.CreateDirectory(\"{ImportDir}\"); UnityEditor.AssetDatabase.Refresh(); return \"ready\";");
        var png = $"{ImportDir}/Walker.png";
        var args = new Dictionary<string, string>
        {
            ["png"] = png, ["prefab"] = $"{ImportDir}/Holder.prefab", ["sprite"] = "Walker_5",
        };
        var sheet = Path.Combine(unity.Project, "Assets", "LightboxE2EImport", "Walker.png");
        var expected = Enumerable.Range(0, 12).Select(i => $"Walker_{i}").ToList();

        // ---- 1. Export, import --------------------------------------------
        var first = UnityExporter.Export(Walker(redrawn: false), sheet);
        Assert.Equal(12, first.SpriteCount);
        Assert.NotNull(first.ImporterPath);
        await unity.Refresh();       // brings in the sheet and compiles the importer
        await unity.UntilReady();
        await ImportWithShippedScript(unity, args);
        output.WriteLine("Unity: " + await unity.Eval(Path.Combine(Scripts, "ReferenceSprite.cs"), args));
        var before = Parse(await unity.Eval(Path.Combine(Scripts, "InspectImport.cs"), args));
        output.WriteLine("After the first import: " + before);

        // ---- 2. Re-export with frame 5 redrawn, import again ----------------
        UnityExporter.Export(Walker(redrawn: true), sheet);
        await unity.Refresh();
        await ImportWithShippedScript(unity, args);
        var after = Parse(await unity.Eval(Path.Combine(Scripts, "InspectImport.cs"), args));
        output.WriteLine("After the re-import: " + after);

        // ---- what must hold ------------------------------------------------
        // Every problem is collected before failing, so one red run shows all
        // of them rather than the first.
        static List<string> Ids(JsonElement e, string field) =>
            e.GetProperty("sprites").EnumerateArray().Select(s => $"{s.GetProperty("name").GetString()}={s.GetProperty(field).GetString()}").ToList();
        static List<(string Path, string Guid, List<string> Keys)> Anims(JsonElement e) =>
            e.GetProperty("anims").EnumerateArray().Select(a => (
                a.GetProperty("path").GetString()!, a.GetProperty("guid").GetString()!,
                a.GetProperty("keys").EnumerateArray().Select(k => k.GetString() ?? "(none)").ToList())).ToList();

        var problems = new List<string>();
        foreach (var (when, state) in new[] { ("first import", before), ("re-import", after) })
        {
            var sprites = state.GetProperty("sprites").GetArrayLength();
            if (sprites != expected.Count) problems.Add($"{when}: {sprites} sprites, not {expected.Count}");
            foreach (var (path, _, keys) in Anims(state))
                if (!keys.SequenceEqual(expected)) problems.Add($"{when}: {path} keys {string.Join(",", keys)}");
            if (state.GetProperty("held").GetString() != "Walker_5")
                problems.Add($"{when}: the prefab holds {state.GetProperty("held").GetString()}, not Walker_5");
        }
        // The sprites keep who they are: the data provider's id, and the file id
        // a reference is made of.
        foreach (var field in new[] { "spriteID", "fileId" })
        {
            var changed = Ids(before, field).Except(Ids(after, field)).Count();
            if (changed > 0) problems.Add($"re-import: {changed} of {Ids(before, field).Count} sprites changed {field}");
        }
        // One clip, the same asset: updated, not copied beside itself.
        var clips = Anims(before).Select(a => $"{a.Path}:{a.Guid}").ToList();
        if (clips.Count != 1 || !clips[0].StartsWith($"{ImportDir}/Walk.anim:"))
            problems.Add($"first import: clips {string.Join(", ", clips)}");
        var again = Anims(after).Select(a => $"{a.Path}:{a.Guid}").ToList();
        if (!again.SequenceEqual(clips)) problems.Add($"re-import: clips {string.Join(", ", again)}, was {string.Join(", ", clips)}");

        var nl = Environment.NewLine + "  ";
        Assert.True(problems.Count == 0, "The shipped importer:" + nl + string.Join(nl, problems));
    }

    /// <summary>
    /// Runs the shipped script's <c>Import</c>. A just-compiled script can
    /// still be mid domain reload, so a missing type is waited out once.
    /// </summary>
    private async Task ImportWithShippedScript(UnityEditorSession unity, Dictionary<string, string> args)
    {
        for (var attempt = 0; ; attempt++)
        {
            var said = await unity.Eval(Path.Combine(Scripts, "RunImporter.cs"), args);
            output.WriteLine("Importer: " + said);
            if (said == "imported") return;
            if (attempt == 3) Assert.Fail($"Unity never compiled LightboxSheetImporter: {said}");
            await unity.UntilReady();
            await Task.Delay(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }
    }

    /// <summary>Twelve frames, a box stepping right, one "Walk" tag over all of them.</summary>
    private static Doc Walker(bool redrawn)
    {
        var doc = DocumentFactory.CreateDoc(200, 120, 12, null);
        doc.Scene.FrameCount = 12;
        var layer = doc.Scene.Layers.First(l => !l.IsBackground);
        while (layer.Cels.Count < 12) layer.Cels.Add(new Cel { Frame = new Frame() });
        for (var i = 0; i < 12; i++)
        {
            if (layer.Cels[i].Frame is not Frame f) continue;
            double x = 20 + i * 8;
            f.Strokes.Add(new Stroke
            {
                Tool = ToolKind.Fill,
                // The redraw changes colour only, so the slicing stays the same
                // and the sheet is what an artist re-exports after a touch-up.
                Color = redrawn && i == 5 ? "#2040c0" : "#c02040",
                Points =
                [
                    new StrokePoint(x, 30, 1), new StrokePoint(x + 30, 30, 1),
                    new StrokePoint(x + 30, 90, 1), new StrokePoint(x, 90, 1),
                ],
                Brush = new BrushSettings { Opacity = 1, AntiAlias = false },
            });
        }
        doc.Scene.Tags = [new AnimationTag { Name = "Walk", Start = 0, End = 11 }];
        return doc;
    }
}
