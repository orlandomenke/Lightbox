using System.Text.Json;
using Avalonia.Headless.XUnit;
using Lightbox.App.Services;
using Lightbox.App.ViewModels;
using Lightbox.Core.Documents;
using Lightbox.Import.Unity;
using Lightbox.Mcp;
using SkiaSharp;
using static Lightbox.App.Tests.GameLinkWriteBackTests;
using static Lightbox.Raster.Tests.UnityFixture;

namespace Lightbox.App.Tests;

/// <summary>
/// Saving a document opened from a game clip writes it back (Q320): straight
/// away when nothing needs a decision, through the write-back window when
/// something does, and never on its own when the artist did not save.
/// </summary>
public class GameSaveWriteBackTests : IDisposable
{
    private const string Clip = "Assets/Hero/Run.anim";

    private readonly string _backups = Path.Combine(Path.GetTempPath(), "lightbox-wbs-" + System.Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_backups, recursive: true); } catch (DirectoryNotFoundException) { }
    }

    private GameWriteBackOptions Options() => new() { BackupDirectory = _backups };

    private static Layer Drawing(Doc doc) => doc.Scene.Layers.First(l => l.Id == doc.GameSource!.Tracks[0].DrawingLayerId);

    /// <summary>Every file under the project and its bytes, to show nothing changed.</summary>
    private static Dictionary<string, byte[]> Snapshot(string root) =>
        Directory.GetFiles(root, "*", SearchOption.AllDirectories).ToDictionary(f => f, File.ReadAllBytes);

    private static void Unchanged(Dictionary<string, byte[]> before, string root)
    {
        var after = Snapshot(root);
        Assert.Equal(before.Keys.Order(), after.Keys.Order());
        foreach (var (f, b) in before) Assert.True(b.AsSpan().SequenceEqual(after[f]), $"{f} changed");
    }

    // ---- clean: written without asking ------------------------------------------

    [Fact]
    public void ACleanRedrawIsWrittenWithoutAsking()
    {
        using var p = Hero();
        var doc = Open(p);
        Fill(doc, 0, OnCanvas(doc, 201), Ink);

        var outcome = GameSaveWriteBack.Run(doc, p.Root, Options());

        Assert.Equal(GameSaveOutcome.Written, outcome.Outcome);
        Assert.NotNull(outcome.Result);
        Assert.Contains("Hero_1", outcome.Said);
        using var after = Read(p);
        Assert.Equal(Ink, after.GetPixel(InTexture(201).MidX, InTexture(201).MidY));
    }

    [Fact]
    public void ASecondSaveWithNothingNewWritesNothingAndKeepsNoSecondCopy()
    {
        using var p = Hero();
        var doc = Open(p);
        Fill(doc, 0, OnCanvas(doc, 201), Ink);
        var first = GameSaveWriteBack.Run(doc, p.Root, Options());
        Assert.Equal(GameSaveOutcome.Written, first.Outcome);
        Assert.Contains(_backups, first.Said);   // where the original went
        var before = Snapshot(p.Root);
        var stamp = File.GetLastWriteTimeUtc(Path.Combine(p.Root, "Assets/Hero.png"));

        var second = GameSaveWriteBack.Run(doc, p.Root, Options());

        Assert.Equal(GameSaveOutcome.Nothing, second.Outcome);
        Assert.Null(second.Said);
        Unchanged(before, p.Root);
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(Path.Combine(p.Root, "Assets/Hero.png")));
        Assert.Single(Directory.GetDirectories(_backups));
    }

    [Fact]
    public void ARetimeAloneIsWrittenWithoutAsking()
    {
        using var p = Hero();
        var doc = Open(p);
        var layer = Drawing(doc);
        layer.Cels.Insert(1, new Cel());   // Hero_1 held a frame longer
        doc.Scene.FrameCount = layer.Cels.Count;
        foreach (var l in doc.Scene.Layers)
            while (l.Cels.Count < doc.Scene.FrameCount) l.Cels.Add(new Cel());
        var anim = Bytes(p, Clip);

        var outcome = GameSaveWriteBack.Run(doc, p.Root, Options());

        Assert.Equal(GameSaveOutcome.Written, outcome.Outcome);
        Assert.Contains("timing", outcome.Said);
        Assert.NotEqual(anim, Bytes(p, Clip));
    }

    [Fact]
    public void ANewDrawingStillWritesTheCellsAndSaysTheTimingWasNot()
    {
        using var p = Hero();
        var doc = Open(p);
        Drawing(doc).Cels[1].Frame = new Frame();   // a drawing the clip has no sprite for
        Fill(doc, 0, OnCanvas(doc, 201), Ink);
        var anim = Bytes(p, Clip);

        var outcome = GameSaveWriteBack.Run(doc, p.Root, Options());

        // Adding frames is not a decision the window can make, so it is said, not asked.
        Assert.Equal(GameSaveOutcome.Written, outcome.Outcome);
        Assert.Contains("no sprite for it", outcome.Said);
        Assert.Equal(anim, Bytes(p, Clip));
    }

    // ---- nothing to write: nothing written, nothing said ------------------------

    [Fact]
    public void NothingDrawnWritesNothingAndSaysNothing()
    {
        using var p = Hero();
        var doc = Open(p);
        var before = Snapshot(p.Root);

        var outcome = GameSaveWriteBack.Run(doc, p.Root, Options());

        Assert.Equal(GameSaveOutcome.Nothing, outcome.Outcome);
        Assert.Null(outcome.Said);
        Unchanged(before, p.Root);
    }

    [Fact]
    public void ADocumentNotFromAGameIsLeftAlone()
    {
        using var p = Hero();
        var doc = Open(p);
        Fill(doc, 0, OnCanvas(doc, 201), Ink);
        doc.GameSource = null;
        var before = Snapshot(p.Root);

        var outcome = GameSaveWriteBack.Run(doc, p.Root, Options());

        Assert.Equal(GameSaveOutcome.NotFromAGame, outcome.Outcome);
        Unchanged(before, p.Root);
    }

    // ---- a decision: the window, and nothing written meanwhile ------------------

    [Fact]
    public void InkPastACellAsksAndWritesNothing()
    {
        using var p = Hero();
        var doc = Open(p);
        var cell = OnCanvas(doc, 201);
        Fill(doc, 0, SKRectI.Create(cell.Left - 14, cell.Top, cell.Width + 14, cell.Height), Ink);
        var before = Snapshot(p.Root);

        var outcome = GameSaveWriteBack.Run(doc, p.Root, Options());

        Assert.Equal(GameSaveOutcome.NeedsTheArtist, outcome.Outcome);
        Assert.Contains("past its cell", outcome.Said);
        Unchanged(before, p.Root);
    }

    [Fact]
    public void ACellChangedInTheGameIsSaidNotAskedAndWritesNothing()
    {
        using var p = Hero();
        var doc = Open(p);
        Fill(doc, 0, OnCanvas(doc, 201), Ink);
        using (var edited = Read(p))
        {
            var t = InTexture(201);
            edited.SetPixel(t.Left + 3, t.Top + 3, SKColors.White);
            using var img = SKImage.FromBitmap(edited);
            p.Write("Assets/Hero.png", img.Encode(SKEncodedImageFormat.Png, 100).ToArray());
        }
        var before = Snapshot(p.Root);

        var outcome = GameSaveWriteBack.Run(doc, p.Root, Options());

        Assert.Equal(GameSaveOutcome.NotWritten, outcome.Outcome);
        Assert.Contains("changed", outcome.Said);
        Unchanged(before, p.Root);
    }

    [Fact]
    public void ATimingThatWouldStrandAnEventAsksAndWritesNothing()
    {
        using var p = Hero();
        // A gameplay event in the last frame of the 6-frame clip.
        var full = Path.Combine(p.Root, Clip);
        File.WriteAllText(full, File.ReadAllText(full).Replace("m_Events: []", "m_Events:\n  - time: 0.45\n    functionName: Hit\n"));
        var doc = Open(p);
        var layer = Drawing(doc);
        layer.Cels.RemoveAt(5);   // Hero_3 held one frame less: the clip ends at 5/12 s
        doc.Scene.FrameCount = 5;
        foreach (var l in doc.Scene.Layers)
            while (l.Cels.Count > doc.Scene.FrameCount) l.Cels.RemoveAt(l.Cels.Count - 1);
        Assert.True(GameLinkWriteBack.Plan(doc, UnityProjectScanner.Scan(p.Root), Options()).CanWrite);
        var before = Snapshot(p.Root);

        var outcome = GameSaveWriteBack.Run(doc, p.Root, Options());

        Assert.Equal(GameSaveOutcome.NeedsTheArtist, outcome.Outcome);
        Assert.Contains("never fire", outcome.Said);
        Unchanged(before, p.Root);
    }

    [Fact]
    public void AStaleCellBesideAnOverflowIsSaidRatherThanOpeningAWindowThatCannotFixIt()
    {
        using var p = Hero();
        var doc = Open(p);
        var cell = OnCanvas(doc, 201);
        Fill(doc, 0, SKRectI.Create(cell.Left - 14, cell.Top, cell.Width + 14, cell.Height), Ink);
        Fill(doc, 2, OnCanvas(doc, 202), Ink);
        using (var edited = Read(p))
        {
            var t = InTexture(202);
            edited.SetPixel(t.Left + 3, t.Top + 3, SKColors.White);
            using var img = SKImage.FromBitmap(edited);
            p.Write("Assets/Hero.png", img.Encode(SKEncodedImageFormat.Png, 100).ToArray());
        }

        var outcome = GameSaveWriteBack.Run(doc, p.Root, Options());

        Assert.Equal(GameSaveOutcome.NotWritten, outcome.Outcome);
        Assert.Contains("Hero_2", outcome.Said);
    }

    [Fact]
    public void ASpriteAnotherClipShowsAsksEvenThoughItCouldBeWritten()
    {
        using var p = Hero();
        p.Clip("Assets/Hero/Dash.anim", Anim("Dash", 12, true, 2 / 12.0, [new Track("", new Key(0, Atlas, 201))]), 2);
        var doc = Open(p);
        Fill(doc, 0, OnCanvas(doc, 201), Ink);
        Assert.True(GameLinkWriteBack.Plan(doc, UnityProjectScanner.Scan(p.Root), Options()).CanWrite);
        var before = Snapshot(p.Root);

        var outcome = GameSaveWriteBack.Run(doc, p.Root, Options());

        Assert.Equal(GameSaveOutcome.NeedsTheArtist, outcome.Outcome);
        Assert.Contains("Dash", outcome.Said);
        Unchanged(before, p.Root);
    }

    [Fact]
    public void ASharedSpriteWrittenThroughTheWindowDoesNotAskAgainOnTheNextSave()
    {
        using var p = Hero();
        p.Clip("Assets/Hero/Dash.anim", Anim("Dash", 12, true, 2 / 12.0, [new Track("", new Key(0, Atlas, 201))]), 2);
        var doc = Open(p);
        Fill(doc, 0, OnCanvas(doc, 201), Ink);
        // The artist confirmed it in the window.
        GameLinkWriteBack.Write(doc, GameLinkWriteBack.Plan(doc, UnityProjectScanner.Scan(p.Root), Options()), Options());
        var before = Snapshot(p.Root);

        var outcome = GameSaveWriteBack.Run(doc, p.Root, Options());

        Assert.Equal(GameSaveOutcome.Nothing, outcome.Outcome);
        Unchanged(before, p.Root);
    }

    [Fact]
    public void NoLinkedFolderIsSaidNotAsked()
    {
        using var p = Hero();
        var doc = Open(p);
        Fill(doc, 0, OnCanvas(doc, 201), Ink);
        var before = Snapshot(p.Root);

        var outcome = GameSaveWriteBack.Run(doc, null, Options());

        Assert.Equal(GameSaveOutcome.NotWritten, outcome.Outcome);
        Assert.False(string.IsNullOrEmpty(outcome.Said));
        Unchanged(before, p.Root);
    }

    // ---- the view model: one command, and the record saved with it --------------

    private static IpcProtocol.Request Req(string op, object? payload = null) => new()
    {
        Op = op,
        Payload = payload is null ? null : JsonSerializer.SerializeToElement(payload, IpcProtocol.Json),
    };

    private static async Task<MainViewModel> LinkedWithClip(Project p)
    {
        var vm = new MainViewModel();
        await vm.GameClips.Link(p.Root);
        var api = new IpcDocumentApi(vm);
        Assert.True((await api.HandleAsync(Req("open_game_clip", new { clip = Clip }))).Ok);
        return vm;
    }

    [AvaloniaFact]
    public async Task SavingWritesTheGameAndTheRecordInOneCommand()
    {
        using var p = Hero();
        var vm = await LinkedWithClip(p);
        var path = Path.Combine(p.Root, "..", Path.GetFileName(p.Root) + "-run.lightbox");
        vm.ActiveTab!.FilePath = path;
        Fill(vm.Doc, 0, OnCanvas(vm.Doc, 201), Ink);
        try
        {
            // The order the window's Save runs: document, game, document again.
            vm.Save();
            var outcome = await vm.WriteBackForSaveAsync(Options());
            Assert.True(vm.ActiveTab!.IsDirty);   // the record moved with the game
            vm.Save();
            vm.SayGameWriteBack(outcome);

            Assert.Equal(GameSaveOutcome.Written, outcome.Outcome);
            using var after = Read(p);
            Assert.Equal(Ink, after.GetPixel(InTexture(201).MidX, InTexture(201).MidY));
            // The record's new hashes went into the same save: nothing left unsaved.
            Assert.False(vm.ActiveTab!.IsDirty);
            var saved = Lightbox.Core.Serialization.DocJson.Load(path);
            Assert.Equal(vm.Doc.GameSource!.Tracks[0].Frames.Select(f => f.SourceHash), saved.GameSource!.Tracks[0].Frames.Select(f => f.SourceHash));
            Assert.Contains("Hero_1", vm.AiStatus);
        }
        finally { File.Delete(path); }
    }

    [AvaloniaFact]
    public async Task AWriteThatRanWhileTheArtistSwitchedTabsMarksTheTabItStartedOn()
    {
        using var p = Hero();
        var vm = await LinkedWithClip(p);
        var clipTab = vm.ActiveTab!;
        Fill(vm.Doc, 0, OnCanvas(vm.Doc, 201), Ink);
        clipTab.MarkSaved();

        var write = vm.WriteBackForSaveAsync(Options());
        vm.NewDocument(new NewDocumentSettings("Other", 64, 64, 12, 72, "#ffffff", false));
        var other = vm.ActiveTab!;
        var outcome = await write;

        Assert.Equal(GameSaveOutcome.Written, outcome.Outcome);
        Assert.True(clipTab.IsDirty, "the clip's record moved; its tab has to know");
        Assert.NotSame(clipTab, other);
        Assert.False(other.IsDirty && other.Doc.GameSource is not null);
    }

    [AvaloniaFact]
    public async Task TheWindowIsCoveredWhileTheGameIsWrittenAndASecondSaveWaitsItsTurn()
    {
        using var p = Hero();
        var vm = await LinkedWithClip(p);
        Fill(vm.Doc, 0, OnCanvas(vm.Doc, 201), Ink);
        Assert.False(vm.IsCovered);

        var first = vm.WriteBackForSaveAsync(Options());
        Assert.True(vm.IsCovered);   // no stroke, tab switch or close while the plan reads the document
        Assert.Contains("Run", vm.CoverText);
        Assert.Equal(0.0, vm.CoverOpacity);   // held off, but not shown yet: a quick write does not flash
        var second = await vm.WriteBackForSaveAsync(Options());
        Assert.True(vm.IsCovered);   // the refusal returned at once; the first is still writing
        var agent = await new IpcDocumentApi(vm).HandleAsync(Req("preview_write_back"));
        var outcome = await first;

        Assert.Equal(GameSaveOutcome.Nothing, second.Outcome);   // refused, not raced
        Assert.False(agent.Ok, "an agent's request while the game is written");
        Assert.Equal(GameSaveOutcome.Written, outcome.Outcome);
        Assert.False(vm.IsCovered);
        Assert.Single(Directory.GetDirectories(_backups));
    }

    [AvaloniaFact]
    public async Task AWriteStillRunningAfterTheDelayShowsTheCoverAndItGoesWhenDone()
    {
        using var p = Hero();
        var vm = await LinkedWithClip(p);
        Fill(vm.Doc, 0, OnCanvas(vm.Doc, 201), Ink);
        var delay = MainViewModel.WriteCoverDelay;
        MainViewModel.WriteCoverDelay = TimeSpan.Zero;   // every write outlasts it
        try
        {
            var write = vm.WriteBackForSaveAsync(Options());
            Assert.True(vm.IsCovered);
            await Task.Yield();
            Assert.Equal(1.0, vm.CoverOpacity);
            await write;
            Assert.False(vm.IsCovered);
            Assert.Equal(0.0, vm.CoverOpacity);
        }
        finally { MainViewModel.WriteCoverDelay = delay; }
    }

    [AvaloniaFact]
    public async Task ASaveThatDidNotLandIsNotCountedEvenOnACleanTab()
    {
        // What tells Save whether the document landed: a clean tab stays clean
        // through a cancelled picker, so cleanliness cannot say it; the count can.
        using var p = Hero();
        var vm = await LinkedWithClip(p);
        var tab = vm.ActiveTab!;
        tab.MarkSaved();
        var before = tab.Saves;

        vm.Save();   // no file and no project: nowhere to save, as after a cancelled picker

        Assert.False(tab.IsDirty);
        Assert.Equal(before, tab.Saves);
    }

    [AvaloniaFact]
    public async Task ADocumentThatIsNotFromAGameNeverReachesTheGame()
    {
        using var p = Hero();
        var vm = new MainViewModel();
        await vm.GameClips.Link(p.Root);
        var before = Snapshot(p.Root);

        var outcome = await vm.WriteBackForSaveAsync(Options());

        Assert.Equal(GameSaveOutcome.NotFromAGame, outcome.Outcome);
        Unchanged(before, p.Root);
    }
}
