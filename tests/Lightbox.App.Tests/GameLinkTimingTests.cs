using Lightbox.App.Services;
using Lightbox.Core.Documents;
using Lightbox.Import.Unity;
using SkiaSharp;
using static Lightbox.App.Tests.GameLinkWriteBackTests;
using static Lightbox.Raster.Tests.UnityFixture;

namespace Lightbox.App.Tests;

/// <summary>
/// Writing a clip's timing back (Q311 stage 1, docs/DESIGN-unity-link.md
/// "Writing timing back"): holds and order on the drawing layer become the
/// clip's sprite keys, only existing sprites, nothing else in the file changes.
/// </summary>
/// <remarks>
/// The fixture clip (<see cref="GameLinkWriteBackTests.Hero"/>) is 6 frames at
/// 12 fps: Hero_1 for 2, Hero_2 for 1, Hero_3 for 3. Its drawing layer is
/// therefore [d1, hold, d2, d3, hold, hold].
/// </remarks>
public class GameLinkTimingTests : IDisposable
{
    private const string Clip = "Assets/Hero/Run.anim";

    private readonly string _backups = Path.Combine(Path.GetTempPath(), "lightbox-wbt-" + System.Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_backups, recursive: true); } catch (DirectoryNotFoundException) { }
    }

    private GameWriteBackOptions Options() => new() { BackupDirectory = _backups };

    private GameWriteBackPlan Plan(Project p, Doc doc) =>
        GameLinkWriteBack.Plan(doc, UnityProjectScanner.Scan(p.Root), Options());

    private static Layer Drawing(Doc doc) => doc.Scene.Layers.First(l => l.Id == doc.GameSource!.Tracks[0].DrawingLayerId);

    /// <summary>One more frame of hold after the drawing at <paramref name="frame"/>, as the timeline's own command does it.</summary>
    private static void Extend(Doc doc, int frame)
    {
        var layer = Drawing(doc);
        layer.Cels.Insert(frame + 1, new Cel());
        doc.Scene.FrameCount = Math.Max(doc.Scene.FrameCount, layer.Cels.Count);
        foreach (var l in doc.Scene.Layers)
            while (l.Cels.Count < doc.Scene.FrameCount) l.Cels.Add(new Cel());
    }

    private static void Swap(Doc doc, int a, int b)
    {
        var cels = Drawing(doc).Cels;
        (cels[a].Frame, cels[b].Frame) = (cels[b].Frame, cels[a].Frame);
    }

    /// <summary>The clip on disk, as (first frame, length, sprite id) — 0 for a blank key.</summary>
    private static List<(int Start, int Length, long Sprite)> Keys(Project p)
    {
        var clip = UnityAnimReader.Read(File.ReadAllText(Path.Combine(p.Root, Clip)), Clip);
        return UnityClipTiming.Exposures(clip.Tracks.Single(), clip.SampleRate, clip.StopTime).Exposures
            .Select(e => (e.Start, e.Length, e.Sprite?.FileId ?? 0)).ToList();
    }

    private static string Why(GameWriteBackPlan plan) =>
        $"{plan.Refused} | timing {plan.Timing.Status}: {plan.Timing.Reason} | " + string.Join("; ", plan.Cells.Select(c => $"{c.Name}:{c.Status}:{c.Reason}"));

    // ---- unchanged is untouched ---------------------------------------------------

    [Fact]
    public void UnchangedTimingLeavesTheClipByteIdenticalAndKeepsNoCopyOfIt()
    {
        using var p = Hero();
        var doc = Open(p);
        Fill(doc, 0, OnCanvas(doc, 201), Ink);
        var anim = Bytes(p, Clip);

        var plan = Plan(p, doc);
        Assert.Equal(GameTimingStatus.Unchanged, plan.Timing.Status);
        Assert.Empty(plan.Timing.Changes);
        var result = GameLinkWriteBack.Write(doc, plan, Options());

        Assert.Equal(anim, Bytes(p, Clip));
        Assert.Null(result.Clip);
        Assert.DoesNotContain(result.Backups, b => b.EndsWith(".anim", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void OpeningRecordsWhichDrawingEachExposureIs()
    {
        using var p = Hero();
        var doc = Open(p);

        var layer = Drawing(doc);
        var frames = doc.GameSource!.Tracks[0].Frames;
        Assert.All(frames, f => Assert.Equal(layer.Cels[f.Start].Frame!.Id, f.Drawing));
        Assert.Equal(frames.Count, frames.Select(f => f.Drawing).Distinct().Count());
    }

    [Fact]
    public void AnOlderRecordWithoutDrawingIdsSavesWithoutTheKey()
    {
        using var p = Hero();
        var doc = Open(p);
        foreach (var f in doc.GameSource!.Tracks[0].Frames) f.Drawing = null;

        var json = Lightbox.Core.Serialization.DocJson.Serialize(doc);

        Assert.DoesNotContain("\"drawing\"", json);
    }

    // ---- holds ---------------------------------------------------------------------

    [Fact]
    public void ALongerHoldIsWrittenToTheClipWithNothingDrawn()
    {
        using var p = Hero();
        var doc = Open(p);
        var png = Bytes(p, "Assets/Hero.png");
        var meta = Bytes(p, "Assets/Hero.png.meta");
        Extend(doc, 0);

        var plan = Plan(p, doc);

        Assert.Equal(GameTimingStatus.Ready, plan.Timing.Status);
        Assert.True(plan.CanWrite, Why(plan));
        Assert.Contains(plan.Timing.Changes, c => c.Contains("Hero_1") && c.Contains("3 frames") && c.Contains("instead of 2"));
        Assert.Contains(plan.Timing.Changes, c => c.Contains("7 frames") && c.Contains("instead of 6"));
        var result = GameLinkWriteBack.Write(doc, plan, Options());

        Assert.Equal([(0, 3, 201L), (3, 1, 202L), (4, 3, 203L)], Keys(p));
        Assert.Equal(Clip, result.Clip);
        Assert.Equal(png, Bytes(p, "Assets/Hero.png"));
        Assert.Equal(meta, Bytes(p, "Assets/Hero.png.meta"));
        Assert.Empty(result.Textures);
    }

    [Fact]
    public void TheClipIsCopiedOutsideTheProjectBeforeItIsReplaced()
    {
        using var p = Hero();
        var doc = Open(p);
        var anim = Bytes(p, Clip);
        var files = Directory.GetFiles(p.Root, "*", SearchOption.AllDirectories).Order().ToList();
        Extend(doc, 3);

        var result = GameLinkWriteBack.Write(doc, Plan(p, doc), Options());

        var backup = Assert.Single(result.Backups, b => b.EndsWith("Run.anim", StringComparison.OrdinalIgnoreCase));
        Assert.StartsWith(_backups, backup);
        Assert.Equal(anim, File.ReadAllBytes(backup));
        // No staging file left behind, nothing new in the project.
        Assert.Equal(files, Directory.GetFiles(p.Root, "*", SearchOption.AllDirectories).Order().ToList());
    }

    [Fact]
    public void AShorterHoldIsWritten()
    {
        using var p = Hero();
        var doc = Open(p);
        Drawing(doc).Cels.RemoveAt(1); // Hero_1 for one frame; the scene stays six long

        GameLinkWriteBack.Write(doc, Plan(p, doc), Options());

        // What Lightbox plays: the last drawing holds to the scene's end.
        Assert.Equal([(0, 1, 201L), (1, 1, 202L), (2, 4, 203L)], Keys(p));
    }

    // ---- order ---------------------------------------------------------------------

    [Fact]
    public void TwoDrawingsSwappedSwapTheirSpritesAndEachCellGetsItsOwnDrawing()
    {
        using var p = Hero();
        var doc = Open(p);
        var blue = new SKColor(0, 255, 255, 255);
        Fill(doc, 2, OnCanvas(doc, 202), Ink);   // Hero_2's drawing
        Fill(doc, 3, OnCanvas(doc, 203), blue);  // Hero_3's drawing
        Swap(doc, 2, 3);

        var plan = Plan(p, doc);
        Assert.True(plan.CanWrite, Why(plan));
        Assert.Equal([3], plan.Cells.Single(c => c.Sprite == 202).Frames);
        Assert.Equal([2], plan.Cells.Single(c => c.Sprite == 203).Frames);
        Assert.Contains(plan.Timing.Changes, c => c.Contains("Hero_3") && c.Contains("instead of Hero_2"));
        GameLinkWriteBack.Write(doc, plan, Options());

        Assert.Equal([(0, 2, 201L), (2, 1, 203L), (3, 3, 202L)], Keys(p));
        using var after = Read(p);
        Assert.Equal(Ink, after.GetPixel(InTexture(202).MidX, InTexture(202).MidY));
        Assert.Equal(blue, after.GetPixel(InTexture(203).MidX, InTexture(203).MidY));
    }

    [Fact]
    public void ADeletedDrawingDropsItsKeyAndTheSpriteStaysInTheSheet()
    {
        using var p = Hero();
        var doc = Open(p);
        var png = Bytes(p, "Assets/Hero.png");
        Drawing(doc).Cels[2].Frame = null; // Hero_2 gone: Hero_1 holds over it

        var plan = Plan(p, doc);
        Assert.Contains(plan.Timing.Changes, c => c.Contains("Hero_2") && c.Contains("no longer shows"));
        GameLinkWriteBack.Write(doc, plan, Options());

        Assert.Equal([(0, 3, 201L), (3, 3, 203L)], Keys(p));
        Assert.Equal(png, Bytes(p, "Assets/Hero.png"));
    }

    [Fact]
    public void ADrawingShownAgainIsASecondKeyOnTheSameSprite()
    {
        using var p = Hero();
        var doc = Open(p);
        var cels = Drawing(doc).Cels;
        cels[5].Frame = cels[0].Frame; // Hero_1's drawing, by reference, for the last frame

        GameLinkWriteBack.Write(doc, Plan(p, doc), Options());

        Assert.Equal([(0, 2, 201L), (2, 1, 202L), (3, 2, 203L), (5, 1, 201L)], Keys(p));
    }

    // ---- new frames are not written yet -------------------------------------------

    [Fact]
    public void ANewDrawingLeavesTheTimingAsItIsAndSaysWhyButTheCellsStillGo()
    {
        using var p = Hero();
        var doc = Open(p);
        var anim = Bytes(p, Clip);
        Drawing(doc).Cels[1].Frame = new Frame(); // a new drawing in Hero_1's hold
        Fill(doc, 0, OnCanvas(doc, 201), Ink);

        var plan = Plan(p, doc);

        Assert.Equal(GameTimingStatus.NotWritten, plan.Timing.Status);
        Assert.Contains("no sprite for it", plan.Timing.Reason);
        Assert.Contains("frame 2", plan.Timing.Reason);
        Assert.True(plan.CanWrite, Why(plan));
        GameLinkWriteBack.Write(doc, plan, Options());
        Assert.Equal(anim, Bytes(p, Clip));
        using var after = Read(p);
        Assert.Equal(Ink, after.GetPixel(InTexture(201).MidX, InTexture(201).MidY));
    }

    [Fact]
    public void AnEmptyLeadInBeforeALateStartIsNotANewFrame()
    {
        using var p = Hero(new Key(1 / 12.0, Atlas, 201), new Key(3 / 12.0, Atlas, 202), new Key(4 / 12.0, Atlas, 203));
        var doc = Open(p);
        Assert.Null(doc.GameSource!.Tracks[0].Frames.FirstOrDefault(f => f.Start == 0));
        Extend(doc, 1);

        var plan = Plan(p, doc);
        Assert.Equal(GameTimingStatus.Ready, plan.Timing.Status);
        GameLinkWriteBack.Write(doc, plan, Options());

        Assert.Equal([(1, 3, 201L), (4, 1, 202L), (5, 2, 203L)], Keys(p));
    }

    [Fact]
    public void AnOlderDocumentReTimedSinceOpeningIsRefusedRatherThanCutAtTheWrongFrames()
    {
        // Without ids the cells can only be cut at the frames the clip opened
        // with; after a re-time those show other drawings, and Hero_2's cell
        // would get Hero_1's drawing. Nothing is written; reopening fixes it.
        using var p = Hero();
        var doc = Open(p);
        foreach (var f in doc.GameSource!.Tracks[0].Frames) f.Drawing = null;
        var anim = Bytes(p, Clip);
        var png = Bytes(p, "Assets/Hero.png");
        Extend(doc, 0);
        Fill(doc, 0, OnCanvas(doc, 201), Ink);

        var plan = Plan(p, doc);

        Assert.Equal(GameTimingStatus.NotWritten, plan.Timing.Status);
        Assert.Contains("reopen", plan.Refused);
        Assert.False(plan.CanWrite);
        Assert.Throws<GameWriteBackException>(() => GameLinkWriteBack.Write(doc, plan, Options()));
        Assert.Equal(anim, Bytes(p, Clip));
        Assert.Equal(png, Bytes(p, "Assets/Hero.png"));
    }

    [Fact]
    public void AnOlderDocumentNotReTimedStillWritesItsCells()
    {
        using var p = Hero();
        var doc = Open(p);
        foreach (var f in doc.GameSource!.Tracks[0].Frames) f.Drawing = null;
        var anim = Bytes(p, Clip);
        Fill(doc, 2, OnCanvas(doc, 202), Ink);

        var plan = Plan(p, doc);

        Assert.Equal(GameTimingStatus.Unchanged, plan.Timing.Status);
        Assert.True(plan.CanWrite, Why(plan));
        GameLinkWriteBack.Write(doc, plan, Options());
        Assert.Equal(anim, Bytes(p, Clip));
        using var after = Read(p);
        Assert.Equal(Ink, after.GetPixel(InTexture(202).MidX, InTexture(202).MidY));
    }

    [Fact]
    public void AClipDrivingTwoRenderersHasItsTimingLeftAlone()
    {
        using var p = new Project();
        p.Write("Assets/Hero.png", AtlasPng(160, 100, HeroCells));
        p.Write("Assets/Hero.png.meta", MultipleMeta(Atlas, 100,
            HeroCells.Select(c => new Sprite(c.Name, c.Id, c.X, c.Y, c.W, c.H, Alignment: 7)).ToArray()));
        p.Clip(Clip, Anim("Run", 12, true, 4 / 12.0,
            [new Track("", new Key(0, Atlas, 201), new Key(2 / 12.0, Atlas, 202)), new Track("Swoosh", new Key(0, Atlas, 203))]), 1);
        var doc = Open(p);
        var anim = Bytes(p, Clip);
        Extend(doc, 0);

        var plan = Plan(p, doc);

        Assert.Equal(GameTimingStatus.NotWritten, plan.Timing.Status);
        Assert.Contains("renderer", plan.Timing.Reason);
        Assert.False(plan.CanWrite);
        Assert.Equal(anim, Bytes(p, Clip));
    }

    // ---- someone else's change -----------------------------------------------------

    [Fact]
    public void TimingChangedInUnityAndHereDifferentlyStopsTheWrite()
    {
        using var p = Hero();
        var doc = Open(p);
        Extend(doc, 0);
        Fill(doc, 0, OnCanvas(doc, 201), Ink);
        // Meanwhile, in Unity: Hero_3 moved a frame later.
        p.Write(Clip, Anim("Run", 12, true, 6 / 12.0, [new Track("", new Key(0, Atlas, 201), new Key(2 / 12.0, Atlas, 202), new Key(4 / 12.0, Atlas, 203))]));
        var png = Bytes(p, "Assets/Hero.png");

        var plan = Plan(p, doc);

        Assert.Equal(GameTimingStatus.Stale, plan.Timing.Status);
        Assert.Contains("Unity", plan.Timing.Reason);
        Assert.False(plan.CanWrite);
        Assert.Throws<GameWriteBackException>(() => GameLinkWriteBack.Write(doc, plan, Options()));
        Assert.Equal(png, Bytes(p, "Assets/Hero.png"));
    }

    [Fact]
    public void TimingChangedOnlyInUnityIsKept()
    {
        using var p = Hero();
        var doc = Open(p);
        Fill(doc, 0, OnCanvas(doc, 201), Ink);
        p.Write(Clip, Anim("Run", 12, true, 6 / 12.0, [new Track("", new Key(0, Atlas, 201), new Key(2 / 12.0, Atlas, 202), new Key(4 / 12.0, Atlas, 203))]));
        var anim = Bytes(p, Clip);

        var plan = Plan(p, doc);

        Assert.Equal(GameTimingStatus.Unchanged, plan.Timing.Status);
        Assert.Contains(plan.Notes, n => n.Contains("timing") && n.Contains("Unity"));
        GameLinkWriteBack.Write(doc, plan, Options());
        Assert.Equal(anim, Bytes(p, Clip));
    }

    [Fact]
    public void AClipEditedBetweenThePreviewAndTheWriteStopsItAndNothingIsWritten()
    {
        using var p = Hero();
        var doc = Open(p);
        Extend(doc, 0);
        Fill(doc, 0, OnCanvas(doc, 201), Ink);
        var plan = Plan(p, doc);
        Assert.True(plan.CanWrite, Why(plan));
        var png = Bytes(p, "Assets/Hero.png");
        // An event added in Unity after the preview: the timing is the same, the file is not.
        var edited = File.ReadAllText(Path.Combine(p.Root, Clip)).Replace("m_Events: []", "m_Events:\n  - time: 0\n    functionName: Hit\n");
        p.Write(Clip, edited);

        var e = Assert.Throws<GameWriteBackException>(() => GameLinkWriteBack.Write(doc, plan, Options()));

        Assert.Contains("Run.anim", e.Message);
        Assert.Equal(edited, File.ReadAllText(Path.Combine(p.Root, Clip)));
        Assert.Equal(png, Bytes(p, "Assets/Hero.png"));
        Assert.Empty(e.Replaced);
    }

    // ---- after the write ------------------------------------------------------------

    [Fact]
    public void TheRecordFollowsTheTimingSoTheNextPreviewHasNothingToWrite()
    {
        using var p = Hero();
        var doc = Open(p);
        Extend(doc, 0);   // [d1, h, h, d2, d3, h, h]
        GameLinkWriteBack.Write(doc, Plan(p, doc), Options());

        var again = Plan(p, doc);

        Assert.Equal(GameTimingStatus.Unchanged, again.Timing.Status);
        Assert.Equal(again.Timing.Before, again.Timing.After);
        var frames = doc.GameSource!.Tracks[0].Frames;
        Assert.Equal([0, 3, 4], frames.Select(f => f.Start));
        Assert.Equal([3, 1, 3], frames.Select(f => f.Length));
    }

    [Fact]
    public void OtherCurvesAndEventsInTheClipSurviveTheWriteBack()
    {
        using var p = new Project();
        p.Write("Assets/Hero.png", AtlasPng(160, 100, HeroCells));
        p.Write("Assets/Hero.png.meta", MultipleMeta(Atlas, 100,
            HeroCells.Select(c => new Sprite(c.Name, c.Id, c.X, c.Y, c.W, c.H, Alignment: 7)).ToArray()));
        var position = "  m_PositionCurves:\n  - curve:\n      serializedVersion: 2\n      m_Curve:\n      - serializedVersion: 3\n        time: 0\n        value: {x: 0, y: 1, z: 0}\n    path: Shadow\n";
        p.Clip(Clip, Anim("Run", 12, true, 6 / 12.0,
            [new Track("", new Key(0, Atlas, 201), new Key(2 / 12.0, Atlas, 202), new Key(3 / 12.0, Atlas, 203))], position, events: 2), 1);
        var doc = Open(p);
        var before = UnityAnimReader.Read(File.ReadAllText(Path.Combine(p.Root, Clip)), Clip);
        var lines = File.ReadAllLines(Path.Combine(p.Root, Clip));
        Swap(doc, 2, 3);

        GameLinkWriteBack.Write(doc, Plan(p, doc), Options());

        var text = File.ReadAllText(Path.Combine(p.Root, Clip));
        var after = UnityAnimReader.Read(text, Clip);
        Assert.Equal(before.Skipped, after.Skipped);
        Assert.Equal(before.Loop, after.Loop);
        Assert.Equal(before.SampleRate, after.SampleRate);
        // Every line that is not a sprite key is still there, in order.
        var kept = lines.Where(l => !l.TrimStart().StartsWith("- time:") && !l.TrimStart().StartsWith("value: {fileID")).ToList();
        var now = text.Split('\n').Where(l => !l.TrimStart().StartsWith("- time:") && !l.TrimStart().StartsWith("value: {fileID")).ToList();
        Assert.Equal(kept, now.Take(kept.Count));
    }
}
