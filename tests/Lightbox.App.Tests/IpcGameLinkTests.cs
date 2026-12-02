using System.ComponentModel;
using System.Reflection;
using System.Text.Json;
using Avalonia.Headless.XUnit;
using Lightbox.App.Services;
using Lightbox.App.ViewModels;
using Lightbox.Mcp;
using ModelContextProtocol.Server;
using SkiaSharp;
using static Lightbox.App.Tests.GameLinkWriteBackTests;
using static Lightbox.Raster.Tests.UnityFixture;

namespace Lightbox.App.Tests;

/// <summary>
/// The Unity link's agent surface (Q300, step 5 of docs/DESIGN-unity-link.md):
/// list the linked game's clips, open one, preview a write-back. Three rules
/// shape it. An agent reaches only the game the artist linked: no argument
/// names a folder (S2), and a clip is one the scan found, never a path the
/// agent made up. The game's full path never leaves the machine through it.
/// And writing back stays the artist's: there is a preview, and no write.
/// </summary>
public class IpcGameLinkTests : BrushStateIsolated
{
    private static IpcProtocol.Request Req(string op, object? payload = null) => new()
    {
        Op = op,
        Payload = payload is null ? null : JsonSerializer.SerializeToElement(payload, IpcProtocol.Json),
    };

    private static async Task<(MainViewModel Vm, IpcDocumentApi Api)> Linked(Project p)
    {
        var vm = new MainViewModel();
        await vm.GameClips.Link(p.Root);
        Assert.Equal(p.Root, vm.GameLinkRoot);
        return (vm, new IpcDocumentApi(vm));
    }

    private static Project HeroWithDash()
    {
        var p = Hero();
        p.Clip("Assets/Hero/Dash.anim", Anim("Dash", 24, true, 3 / 24.0, [new Track("", new Key(0, Atlas, 201), new Key(1 / 24.0, Atlas, 203))]), 2);
        return p;
    }

    // ---- list_game_clips -------------------------------------------------------

    [AvaloniaFact]
    public async Task WithoutALinkTheListSaysWhereTheArtistLinksOne()
    {
        var api = new IpcDocumentApi(new MainViewModel());
        var resp = await api.HandleAsync(Req("list_game_clips"));

        Assert.False(resp.Ok);
        Assert.Contains("Game clips", resp.Error);
    }

    [AvaloniaFact]
    public async Task EachClipIsNamedByItsPathInsideTheGame()
    {
        using var p = HeroWithDash();
        var (_, api) = await Linked(p);

        var resp = await api.HandleAsync(Req("list_game_clips"));

        Assert.True(resp.Ok, resp.Error);
        var clips = resp.Payload!.Value.GetProperty("clips").EnumerateArray().ToList();
        Assert.Equal(["Assets/Hero/Dash.anim", "Assets/Hero/Run.anim"], clips.Select(c => c.GetProperty("clip").GetString()).Order());
        var run = clips.Single(c => c.GetProperty("name").GetString() == "Run");
        Assert.Equal(12, run.GetProperty("fps").GetDouble());
        Assert.Equal(6, run.GetProperty("length").GetInt32());
        Assert.Equal(["Dash"], run.GetProperty("sharesSpritesWith").EnumerateArray().Select(e => e.GetString()));
    }

    [AvaloniaFact]
    public async Task TheGamesFullPathNeverLeavesThroughTheList()
    {
        // The folder sits under the artist's user directory; a model provider
        // has no need of their account name. The game is named, not located.
        using var p = Hero();
        var (_, api) = await Linked(p);

        var resp = await api.HandleAsync(Req("list_game_clips"));

        var raw = resp.Payload!.Value.GetRawText();
        Assert.DoesNotContain(JsonEncodedText.Encode(p.Root).ToString(), raw, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(JsonEncodedText.Encode(Path.GetTempPath().TrimEnd('\\', '/')).ToString(), raw, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(Path.GetFileName(p.Root), resp.Payload!.Value.GetProperty("game").GetString());
    }

    // ---- open_game_clip --------------------------------------------------------

    [AvaloniaFact]
    public async Task OpeningAListedClipMakesItTheDocumentBeingWorkedOn()
    {
        using var p = HeroWithDash();
        var (vm, api) = await Linked(p);

        var resp = await api.HandleAsync(Req("open_game_clip", new { clip = "Assets/Hero/Dash.anim" }));

        Assert.True(resp.Ok, resp.Error);
        Assert.Equal("Assets/Hero/Dash.anim", vm.Doc.GameSource?.Clip);
        Assert.Equal("Dash", resp.Payload!.Value.GetProperty("opened").GetString());
    }

    [AvaloniaTheory]
    [InlineData("Assets/Hero/Nope.anim")]
    [InlineData("../outside.anim")]
    [InlineData("Assets/../../outside.anim")]
    [InlineData(@"C:\Windows\win.ini")]
    [InlineData(@"\\attacker-host\share\x.anim")]
    [InlineData("Assets/Hero.png")]
    public async Task OnlyAClipTheScanFoundCanBeOpened(string clip)
    {
        using var p = Hero();
        var (vm, api) = await Linked(p);
        var before = vm.Doc;

        var resp = await api.HandleAsync(Req("open_game_clip", new { clip }));

        Assert.False(resp.Ok);
        Assert.Contains("list_game_clips", resp.Error);
        Assert.Same(before, vm.Doc);
    }

    [AvaloniaFact]
    public async Task WithoutALinkNothingOpens()
    {
        var vm = new MainViewModel();
        var before = vm.Doc;
        var resp = await new IpcDocumentApi(vm).HandleAsync(Req("open_game_clip", new { clip = "Assets/Hero/Run.anim" }));

        Assert.False(resp.Ok);
        Assert.Same(before, vm.Doc);
    }

    // ---- preview_write_back ----------------------------------------------------

    [AvaloniaFact]
    public async Task ThePreviewReportsEverySpriteAndShowsTheComparison()
    {
        using var p = Hero();
        var (vm, api) = await Linked(p);
        Assert.True((await api.HandleAsync(Req("open_game_clip", new { clip = "Assets/Hero/Run.anim" }))).Ok);
        Fill(vm.Doc, 0, OnCanvas(vm.Doc, 201), Ink);

        var resp = await api.HandleAsync(Req("preview_write_back"));

        Assert.True(resp.Ok, resp.Error);
        var report = resp.Payload!.Value;
        Assert.True(report.GetProperty("canWrite").GetBoolean());
        var sprites = report.GetProperty("sprites").EnumerateArray().ToList();
        Assert.Equal(3, sprites.Count);
        var hero1 = sprites.Single(s => s.GetProperty("name").GetString() == "Hero_1");
        Assert.Equal("ready", hero1.GetProperty("status").GetString());
        // 0-based, as get_frame_strokes takes them: the agent's next call uses these.
        Assert.Equal([0], hero1.GetProperty("frames").EnumerateArray().Select(f => f.GetInt32()));
        Assert.Equal("notDrawn", sprites.Single(s => s.GetProperty("name").GetString() == "Hero_2").GetProperty("status").GetString());

        // The picture: the game's cell beside the new one, for the ready sprite.
        using var picture = Lightbox.Raster.PngCodec.Decode(report.GetProperty("pngBase64").GetString()!);
        Assert.True(picture.Width > 0 && picture.Height > 0);
        var colours = Enumerable.Range(0, picture.Width).SelectMany(x => Enumerable.Range(0, picture.Height).Select(y => picture.GetPixel(x, y))).ToHashSet();
        Assert.Contains(HeroCells.Single(c => c.Id == 201).Fill, colours);
        Assert.Contains(Ink, colours);
    }

    [AvaloniaFact]
    public async Task ThePreviewReportsWhatTimingWouldChangeAndWritesNone()
    {
        using var p = Hero();
        var (vm, api) = await Linked(p);
        Assert.True((await api.HandleAsync(Req("open_game_clip", new { clip = "Assets/Hero/Run.anim" }))).Ok);
        var layer = vm.Doc.Scene.Layers.First(l => l.Id == vm.Doc.GameSource!.Tracks[0].DrawingLayerId);
        (layer.Cels[2].Frame, layer.Cels[3].Frame) = (layer.Cels[3].Frame, layer.Cels[2].Frame);
        var anim = Bytes(p, "Assets/Hero/Run.anim");

        var resp = await api.HandleAsync(Req("preview_write_back"));

        Assert.True(resp.Ok, resp.Error);
        var report = resp.Payload!.Value;
        // Timing alone is something to write: the artist's button, not the agent's.
        Assert.True(report.GetProperty("canWrite").GetBoolean());
        var timing = report.GetProperty("timing");
        Assert.Equal("ready", timing.GetProperty("status").GetString());
        Assert.Contains(timing.GetProperty("changes").EnumerateArray(), c => c.GetString()!.Contains("instead of Hero_2"));
        var after = timing.GetProperty("after").EnumerateArray().ToList();
        Assert.Equal(["Hero_1", "Hero_3", "Hero_2"], after.Select(e => e.GetProperty("sprite").GetString()));
        Assert.Equal([0, 2, 3], after.Select(e => e.GetProperty("start").GetInt32()));
        Assert.Contains("timing", report.GetProperty("next").GetString());
        Assert.Equal(anim, Bytes(p, "Assets/Hero/Run.anim"));
    }

    [AvaloniaFact]
    public async Task ThePreviewNamesASheetWhoseRedrawIsLaidOnItsBackground()
    {
        // Q312: an RGB sheet with a white surround takes a redraw on white.
        using var p = OpaqueHero(rgb: true, (_, _) => Paper);
        var (vm, api) = await Linked(p);
        Assert.True((await api.HandleAsync(Req("open_game_clip", new { clip = "Assets/Hero/Run.anim" }))).Ok);
        Fill(vm.Doc, 0, OnCanvas(vm.Doc, 201), Ink);

        var report = (await api.HandleAsync(Req("preview_write_back"))).Payload!.Value;

        var bg = Assert.Single(report.GetProperty("laidOnBackground").EnumerateArray());
        Assert.Equal("Assets/Hero.png", bg.GetProperty("texture").GetString());
        Assert.Equal("#ffffff", bg.GetProperty("colour").GetString());
        Assert.True(bg.GetProperty("staysRgb").GetBoolean());
        Assert.Contains(report.GetProperty("notes").EnumerateArray(), n => n.GetString()!.Contains("#ffffff"));
    }

    [AvaloniaFact]
    public async Task ASheetWithRealTransparencyHasNoBackgroundInThePreview()
    {
        using var p = Hero();
        var (vm, api) = await Linked(p);
        Assert.True((await api.HandleAsync(Req("open_game_clip", new { clip = "Assets/Hero/Run.anim" }))).Ok);
        Fill(vm.Doc, 0, OnCanvas(vm.Doc, 201), Ink);

        var report = (await api.HandleAsync(Req("preview_write_back"))).Payload!.Value;

        Assert.False(report.TryGetProperty("laidOnBackground", out _)); // absent, not empty
    }

    [AvaloniaFact]
    public async Task ThePreviewWritesNothing()
    {
        using var p = Hero();
        var (vm, api) = await Linked(p);
        Assert.True((await api.HandleAsync(Req("open_game_clip", new { clip = "Assets/Hero/Run.anim" }))).Ok);
        Fill(vm.Doc, 0, OnCanvas(vm.Doc, 201), Ink);
        var bytes = Bytes(p, "Assets/Hero.png");
        var files = Directory.GetFiles(p.Root, "*", SearchOption.AllDirectories).Order().ToList();

        Assert.True((await api.HandleAsync(Req("preview_write_back"))).Ok);

        Assert.Equal(bytes, Bytes(p, "Assets/Hero.png"));
        Assert.Equal(files, Directory.GetFiles(p.Root, "*", SearchOption.AllDirectories).Order());
    }

    [AvaloniaFact]
    public async Task ABlockedWriteSaysWhy()
    {
        using var p = Hero();
        var (vm, api) = await Linked(p);
        Assert.True((await api.HandleAsync(Req("open_game_clip", new { clip = "Assets/Hero/Run.anim" }))).Ok);
        Fill(vm.Doc, 0, OnCanvas(vm.Doc, 201), Ink);
        p.Write("Assets/Hero.png", AtlasPng(160, 100, HeroCells.Select(c => c with { Fill = SKColors.White })));   // changed in Unity since

        var report = (await api.HandleAsync(Req("preview_write_back"))).Payload!.Value;

        Assert.False(report.GetProperty("canWrite").GetBoolean());
        var hero1 = report.GetProperty("sprites").EnumerateArray().Single(s => s.GetProperty("name").GetString() == "Hero_1");
        Assert.Equal("stale", hero1.GetProperty("status").GetString());
        Assert.False(string.IsNullOrWhiteSpace(hero1.GetProperty("reason").GetString()));
    }

    /// <summary>Every colour in a PNG.</summary>
    private static HashSet<SKColor> Colours(string pngBase64)
    {
        using var picture = Lightbox.Raster.PngCodec.Decode(pngBase64);
        return Enumerable.Range(0, picture.Width).SelectMany(x => Enumerable.Range(0, picture.Height).Select(y => picture.GetPixel(x, y))).ToHashSet();
    }

    [AvaloniaFact]
    public async Task ABlockedSpritesPictureShowsTheRedrawNotTheGameTwice()
    {
        // The art director's catch: a blocked sprite's right-hand cell was the
        // game's own, so the row that most needed comparing showed no change.
        using var p = Hero();
        var (vm, api) = await Linked(p);
        Assert.True((await api.HandleAsync(Req("open_game_clip", new { clip = "Assets/Hero/Run.anim" }))).Ok);
        var cell = OnCanvas(vm.Doc, 201);
        Fill(vm.Doc, 0, SKRectI.Create(cell.Left, cell.Top, cell.Width + 6, cell.Height), Ink);   // past the right edge

        var report = (await api.HandleAsync(Req("preview_write_back"))).Payload!.Value;

        var hero1 = report.GetProperty("sprites").EnumerateArray().Single(s => s.GetProperty("name").GetString() == "Hero_1");
        Assert.Equal("overflow", hero1.GetProperty("status").GetString());
        Assert.Equal(6, hero1.GetProperty("inkPastCell").GetProperty("right").GetInt32());
        Assert.Equal("overflow", report.GetProperty("pictured")[0].GetProperty("status").GetString());
        Assert.Contains(Ink, Colours(report.GetProperty("pngBase64").GetString()!));
    }

    [AvaloniaFact]
    public async Task CutOffInkIsReportedEvenWhenItWouldNotBlock()
    {
        using var p = Hero();
        var (vm, api) = await Linked(p);
        Assert.True((await api.HandleAsync(Req("open_game_clip", new { clip = "Assets/Hero/Run.anim" }))).Ok);
        var cell = OnCanvas(vm.Doc, 201);
        Fill(vm.Doc, 0, SKRectI.Create(cell.Left, cell.Top, cell.Width + 6, cell.Height), Ink);

        var report = (await api.HandleAsync(Req("preview_write_back", new { clipOverflow = true }))).Payload!.Value;

        var hero1 = report.GetProperty("sprites").EnumerateArray().Single(s => s.GetProperty("name").GetString() == "Hero_1");
        Assert.Equal("ready", hero1.GetProperty("status").GetString());
        Assert.True(hero1.GetProperty("inkWillBeCut").GetBoolean());
        Assert.Equal(6, hero1.GetProperty("inkPastCell").GetProperty("right").GetInt32());
    }

    [AvaloniaFact]
    public async Task AReadySpriteOtherClipsShowIsCalledOut()
    {
        using var p = HeroWithDash();
        var (vm, api) = await Linked(p);
        Assert.True((await api.HandleAsync(Req("open_game_clip", new { clip = "Assets/Hero/Run.anim" }))).Ok);
        Fill(vm.Doc, 0, OnCanvas(vm.Doc, 201), Ink);   // Hero_1, which Dash shows too

        var report = (await api.HandleAsync(Req("preview_write_back"))).Payload!.Value;

        Assert.Contains("Dash", report.GetProperty("next").GetString());
        Assert.Contains("tell the artist", report.GetProperty("next").GetString());
    }

    [AvaloniaFact]
    public async Task ThePreviewPlansTheDocumentAsItWasAskedAbout()
    {
        // The plan renders off the UI thread while the artist may go on
        // drawing; it reads a copy taken when the agent asked, never the live
        // document mid-edit.
        using var p = Hero();
        var (vm, api) = await Linked(p);
        Assert.True((await api.HandleAsync(Req("open_game_clip", new { clip = "Assets/Hero/Run.anim" }))).Ok);
        Fill(vm.Doc, 0, OnCanvas(vm.Doc, 201), Ink);

        var pending = api.HandleAsync(Req("preview_write_back"));
        var later = new SKColor(0, 255, 255, 255);
        Fill(vm.Doc, 0, OnCanvas(vm.Doc, 201), later);   // drawn while the plan is under way
        var report = (await pending).Payload!.Value;

        var colours = Colours(report.GetProperty("pngBase64").GetString()!);
        Assert.Contains(Ink, colours);
        Assert.DoesNotContain(later, colours);
    }

    [Fact]
    public void CellsOfOneSizeShareAScaleSoTheirSizesCompare()
    {
        var shared = IpcDocumentApi.Scales([(40, 60), (32, 50), (60, 40)]);
        Assert.Single(shared.Distinct());
        Assert.Equal(2, shared[0]);   // 60 px enlarged by whole pixels into 128

        var apart = IpcDocumentApi.Scales([(16, 16), (100, 100)]);
        Assert.Equal(4, apart[0]);    // too far apart to share: each its own
        Assert.Equal(1, apart[1]);
        Assert.True(IpcDocumentApi.Scales([(512, 256)])[0] < 1);
    }

    [Fact]
    public void AFullPictureStaysUnderTheSizeAClientWouldShrink()
    {
        // Past ~1,568 px on its long edge a client resamples the image, and the
        // whole-pixel enlargement of pixel art is lost.
        Assert.True(IpcDocumentApi.Gap + IpcDocumentApi.MaxPictured * (IpcDocumentApi.CellSide + IpcDocumentApi.Gap) <= 1568);
    }

    [AvaloniaFact]
    public async Task AProjectOpenedWhileAClipIsOpeningGetsNoneOfIt()
    {
        // The guardian's catch: the agent opens a clip of game A, the artist
        // opens project B before the import finishes, and A's clip landed in B.
        using var p = Hero();
        var (vm, api) = await Linked(p);
        var b = Path.Combine(Path.GetTempPath(), $"lightbox-ipc-{System.Guid.NewGuid():N}.lbproj");
        try
        {
            var pending = api.HandleAsync(Req("open_game_clip", new { clip = "Assets/Hero/Run.anim" }));
            vm.NewProject(b, "B");   // runs before the import's continuation can: both are on this thread
            var resp = await pending;

            Assert.False(resp.Ok);
            Assert.Contains("project changed", resp.Error);
            Assert.Empty(vm.ProjectDocker.Project!.Manifest.Documents);
            Assert.False(vm.GameClips.Busy);
        }
        finally
        {
            try { Directory.Delete(b, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    [AvaloniaFact]
    public async Task TheGamesFullPathNeverLeavesThroughAnErrorEither()
    {
        // A texture gone after the clip opened: the reasons that come back are
        // built from the scanner's full paths, which must still be taken out.
        using var p = Hero();
        var (vm, api) = await Linked(p);
        Assert.True((await api.HandleAsync(Req("open_game_clip", new { clip = "Assets/Hero/Run.anim" }))).Ok);
        Fill(vm.Doc, 0, OnCanvas(vm.Doc, 201), Ink);
        File.Delete(Path.Combine(p.Root, "Assets/Hero.png"));

        var resp = await api.HandleAsync(Req("preview_write_back"));

        var said = resp.Ok ? resp.Payload!.Value.GetRawText() : resp.Error!;
        var user = Path.GetTempPath().TrimEnd('\\', '/');
        foreach (var form in new[] { p.Root, p.Root.Replace('\\', '/'), user, user.Replace('\\', '/') })
            Assert.DoesNotContain(JsonEncodedText.Encode(form).ToString(), said, StringComparison.OrdinalIgnoreCase);
    }

    [AvaloniaFact]
    public async Task TheGamesFullPathNeverLeavesWhenTheArtistSwitchesProjectMidPreview()
    {
        // The guardian's second catch: the link is per project, so a scrub that
        // reads it when the reply is built finds project B's link — none — and
        // lets game A's full path through. The game asked about is the one taken out.
        using var p = Hero();
        var (vm, api) = await Linked(p);
        Assert.True((await api.HandleAsync(Req("open_game_clip", new { clip = "Assets/Hero/Run.anim" }))).Ok);
        Fill(vm.Doc, 0, OnCanvas(vm.Doc, 201), Ink);
        File.Delete(Path.Combine(p.Root, "Assets/Hero.png"));
        var b = Path.Combine(Path.GetTempPath(), $"lightbox-ipc-{System.Guid.NewGuid():N}.lbproj");
        try
        {
            var pending = api.HandleAsync(Req("preview_write_back"));
            vm.NewProject(b, "B");   // before the plan's continuation: both are on this thread
            Assert.Null(vm.GameLinkRoot);
            var resp = await pending;

            var said = resp.Ok ? resp.Payload!.Value.GetRawText() : resp.Error!;
            Assert.Contains("Hero", said);   // the reply did say something about the game
            var user = Path.GetTempPath().TrimEnd('\\', '/');
            foreach (var form in new[] { p.Root, p.Root.Replace('\\', '/'), user, user.Replace('\\', '/') })
                Assert.DoesNotContain(JsonEncodedText.Encode(form).ToString(), said, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            try { Directory.Delete(b, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    [AvaloniaFact]
    public async Task ANullClipIsRefusedNotThrown()
    {
        using var p = Hero();
        var (_, api) = await Linked(p);
        var resp = await api.HandleAsync(new IpcProtocol.Request
        {
            Op = "open_game_clip",
            Payload = JsonDocument.Parse("""{"clip":null}""").RootElement.Clone(),
        });
        Assert.False(resp.Ok);
        Assert.Contains("list_game_clips", resp.Error);
    }

    [AvaloniaFact]
    public async Task ADocumentNotFromAGameHasNothingToPreview()
    {
        using var p = Hero();
        var (_, api) = await Linked(p);

        var resp = await api.HandleAsync(Req("preview_write_back"));

        Assert.False(resp.Ok);
        Assert.Contains("open_game_clip", resp.Error);
    }

    [AvaloniaFact]
    public async Task ThePreviewReadsOnlyTheLinkedGame()
    {
        // A clip opened from one game, previewed while another is linked, must
        // not be planned against the wrong project.
        using var p = Hero();
        using var other = Hero();
        var (vm, api) = await Linked(p);
        Assert.True((await api.HandleAsync(Req("open_game_clip", new { clip = "Assets/Hero/Run.anim" }))).Ok);
        Fill(vm.Doc, 0, OnCanvas(vm.Doc, 201), Ink);
        File.Delete(Path.Combine(other.Root, "Assets/Hero/Run.anim"));
        await vm.GameClips.Link(other.Root);

        var resp = await api.HandleAsync(Req("preview_write_back"));

        Assert.False(resp.Ok);
        Assert.Contains("Run.anim", resp.Error);
    }

    // ---- the surface itself ------------------------------------------------------

    [AvaloniaFact]
    public async Task EveryOtherOpStillAnswersThroughTheAsyncDoor()
    {
        var api = new IpcDocumentApi(new MainViewModel());
        var resp = await api.HandleAsync(Req("get_scene"));
        Assert.True(resp.Ok, resp.Error);
    }

    private static Dictionary<string, MethodInfo> Tools() =>
        typeof(LightboxTools).GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Select(m => (m, a: m.GetCustomAttribute<McpServerToolAttribute>()))
            .Where(x => x.a?.Name is not null)
            .ToDictionary(x => x.a!.Name!, x => x.m);

    [Fact]
    public void TheAgentCanPreviewAWriteBackButNeverMakeOne()
    {
        var tools = Tools();
        Assert.Contains("list_game_clips", tools.Keys);
        Assert.Contains("open_game_clip", tools.Keys);
        Assert.Contains("preview_write_back", tools.Keys);
        Assert.DoesNotContain(tools.Keys, n => n.Contains("write", StringComparison.OrdinalIgnoreCase) && n != "preview_write_back");
        var description = tools["preview_write_back"].GetCustomAttribute<DescriptionAttribute>()!.Description;
        Assert.Contains("Write back to game", description);
    }

    [Fact]
    public void ThePreviewsPictureTravelsOnceAsAnImageNotAgainAsText()
    {
        using var doc = JsonDocument.Parse("""{"canWrite":true,"sprites":[],"pngBase64":"iVBORw0KGgo="}""");
        var text = LightboxTools.ReportWithoutImage(doc.RootElement);
        Assert.DoesNotContain("pngBase64", text);
        Assert.DoesNotContain("iVBORw0KGgo", text);
        Assert.Contains("canWrite", text);
    }

    [Fact]
    public void NoGameToolTakesAFolder()
    {
        // S2: a tool's argument never names the filesystem outside what the
        // artist configured. The linked game is the artist's choice.
        foreach (var name in new[] { "list_game_clips", "open_game_clip", "preview_write_back" })
        {
            var parameters = Tools()[name].GetParameters().Where(x => x.ParameterType != typeof(CancellationToken)).Select(x => x.Name!).ToList();
            Assert.DoesNotContain(parameters, n => n.Contains("root", StringComparison.OrdinalIgnoreCase)
                                                   || n.Contains("folder", StringComparison.OrdinalIgnoreCase)
                                                   || n.Contains("dir", StringComparison.OrdinalIgnoreCase));
        }
    }
}
