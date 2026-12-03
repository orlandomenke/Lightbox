using Lightbox.App.Services;
using Lightbox.Core.Documents;
using Lightbox.Import.Unity;
using SkiaSharp;
using static Lightbox.App.Tests.GameLinkWriteBackTests;
using static Lightbox.Raster.Tests.UnityFixture;

namespace Lightbox.App.Tests;

/// <summary>
/// A game clip that starts empty and grows through the link (Q315, Q318,
/// Q319; docs/DESIGN-unity-link.md "Growing a sheet that starts empty"):
/// <i>New game clip</i> makes the four files, and each write-back adds the new
/// drawings as new sprites in free grid cells and keys them with their holds.
/// The rule every test here leans on: an existing sprite never moves and never
/// changes id.
/// </summary>
public class GameLinkGrowTests : IDisposable
{
    private const string Folder = "Assets/Hero";
    private const string Clip = "Assets/Hero/Walk.anim";
    private const string Sheet = "Assets/Hero/Walk.png";

    private readonly string _backups = Path.Combine(Path.GetTempPath(), "lightbox-grow-" + System.Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_backups, recursive: true); } catch (DirectoryNotFoundException) { }
    }

    private GameWriteBackOptions Options() => new() { BackupDirectory = _backups };

    private static readonly SKColor[] Colours =
        [new(255, 0, 0), new(0, 160, 0), new(0, 0, 255), new(200, 120, 0), new(120, 0, 200), new(0, 140, 160)];

    internal static Project Game()
    {
        var p = new Project();
        Directory.CreateDirectory(Path.Combine(p.Root, "Assets", "Hero"));
        return p;
    }

    internal static UnityNewClipSpec Spec(int cellW = 16, int cellH = 24) =>
        new("Walk", cellW, cellH, 12, Loop: true, PivotX: 0.5, PivotY: 0);

    internal static Doc Create(Project p, UnityNewClipSpec? spec = null) =>
        GameClipCreate.Create(p.Root, new NewGameClipRequest(Folder, spec ?? Spec())).Doc;

    private static Layer Drawing(Doc doc) => doc.Scene.Layers.First(l => l.Id == doc.GameSource!.Tracks[0].DrawingLayerId);

    /// <summary>Appends a new drawing held for <paramref name="hold"/> frames; returns the frame it starts on.</summary>
    internal static int AddDrawing(Doc doc, int hold = 1)
    {
        var start = doc.Scene.FrameCount;
        var layer = Drawing(doc);
        while (layer.Cels.Count < start) layer.Cels.Add(new Cel());
        layer.Cels.Add(new Cel { Frame = new Frame() });
        for (var i = 1; i < hold; i++) layer.Cels.Add(new Cel());
        doc.Scene.FrameCount = start + hold;
        return start;
    }

    /// <summary>A solid mark covering the cell, a different colour per drawing, and a dot at its top-left so a flip shows.</summary>
    internal static void Ink(Doc doc, int frame, int n)
    {
        var (w, h) = (doc.Scene.Width, doc.Scene.Height);
        Fill(doc, frame, SKRectI.Create(2, 4, w - 4, h - 6), Colours[n % Colours.Length]);
        Fill(doc, frame, SKRectI.Create(0, 0, 1, 1), SKColors.Black);
    }

    private GameWriteBackPlan Plan(Project p, Doc doc) => GameLinkWriteBack.Plan(doc, UnityProjectScanner.Scan(p.Root), Options());

    private GameWriteBackResult WriteBack(Project p, Doc doc)
    {
        var plan = Plan(p, doc);
        Assert.True(plan.CanWrite, Why(plan));
        return GameLinkWriteBack.Write(doc, plan, Options());
    }

    private static string Why(GameWriteBackPlan plan) =>
        $"{plan.Refused} | timing {plan.Timing.Status}: {plan.Timing.Reason} | " + string.Join("; ", plan.Cells.Select(c => $"{c.Name}:{c.Status}:{c.Reason}"));

    private static UnityTextureMeta Meta(Project p)
    {
        var (w, h) = Size(p);
        return UnityTextureMetaReader.Read(File.ReadAllText(Path.Combine(p.Root, Sheet + ".meta")), Sheet + ".meta", "Walk", w, h);
    }

    private static (int W, int H) Size(Project p)
    {
        using var s = File.OpenRead(Path.Combine(p.Root, Sheet));
        return PngHeader.ReadSize(s, Sheet);
    }

    private static List<(int Start, int Length, long Sprite)> Keys(Project p)
    {
        var clip = UnityAnimReader.Read(File.ReadAllText(Path.Combine(p.Root, Clip)), Clip);
        return UnityClipTiming.Exposures(clip.Tracks.Single(), clip.SampleRate, clip.StopTime).Exposures
            .Select(e => (e.Start, e.Length, e.Sprite?.FileId ?? 0)).ToList();
    }

    /// <summary>A sprite's pixels in the PNG, read through its Unity rect.</summary>
    private static byte[] Pixels(Project p, UnitySpriteSlice s)
    {
        using var bmp = Read(p, Sheet);
        var o = new byte[s.Width * s.Height * 4];
        for (var y = 0; y < s.Height; y++)
        for (var x = 0; x < s.Width; x++)
        {
            var c = bmp.GetPixel(s.UnityX + x, s.Top + y);
            var i = (y * s.Width + x) * 4;
            (o[i], o[i + 1], o[i + 2], o[i + 3]) = (c.Red, c.Green, c.Blue, c.Alpha);
        }
        return o;
    }

    // ---- creating ---------------------------------------------------------------------

    [Fact]
    public void ANewClipIsFourFilesTheScanListsAsAnEmptySpriteClip()
    {
        using var p = Game();
        var result = GameClipCreate.Create(p.Root, new NewGameClipRequest(Folder, Spec()));

        foreach (var f in new[] { Sheet, Sheet + ".meta", Clip, Clip + ".meta" })
            Assert.True(File.Exists(Path.Combine(p.Root, f)), f);
        // The .meta files first: Unity never sees an asset without its own and mints another guid.
        Assert.Equal([Sheet + ".meta", Clip + ".meta", Sheet, Clip], result.Created);
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(p.Root, "Assets", "Hero"), ".*"));   // no staging file left

        var index = UnityProjectScanner.Scan(p.Root);
        var entry = Assert.Single(index.Clips);
        Assert.Equal(Clip, entry.RelativePath);
        Assert.Equal((16, 24), Size(p));
        Assert.Empty(Meta(p).Slices);
        Assert.Equal(Sheet, index.AssetPath(Meta(p).Guid));

        var doc = result.Doc;
        Assert.Equal((16, 24, 12, 1), (doc.Scene.Width, doc.Scene.Height, doc.Scene.Fps, doc.Scene.FrameCount));
        var grid = doc.GameSource!.Grid!;
        Assert.Equal((Meta(p).Guid, Sheet, 16, 24, 128), (grid.Texture, grid.TexturePath, grid.CellWidth, grid.CellHeight, grid.Columns));
        Assert.Equal(Clip, doc.GameSource.Clip);
        Assert.NotNull(Drawing(doc).Cels[0].Frame);
    }

    [Fact]
    public void CreatingRefusesToReplaceAnythingOrToWriteOutsideTheGamesAssets()
    {
        using var p = Game();
        p.Write("Assets/Hero/Walk.anim", "already here");
        var taken = Assert.Throws<GameWriteBackException>(() => Create(p));
        Assert.Contains("Walk.anim already exists", taken.Message);
        Assert.False(File.Exists(Path.Combine(p.Root, Sheet)), "nothing is written when one file is in the way");

        string? Problem(string folder) => GameClipCreate.Problem(p.Root, new NewGameClipRequest(folder, Spec() with { Name = "Run" }));
        Assert.NotNull(Problem("ProjectSettings"));
        Assert.NotNull(Problem("Assets/../ProjectSettings"));
        Assert.NotNull(Problem("Assets/Missing"));
        Assert.NotNull(Problem("C:/Elsewhere"));
        Assert.Null(Problem("Assets/Hero"));
        Assert.Null(Problem("Assets"));
    }

    [Fact]
    public void AGridDocumentKeepsItsGridAndAnOrdinaryOneWritesNoGridKey()
    {
        using var p = Game();
        var doc = Create(p);
        var json = Lightbox.Core.Serialization.DocJson.Serialize(doc);
        var back = Lightbox.Core.Serialization.DocJson.Deserialize(json);
        Assert.Equal(16, back.GameSource!.Grid!.CellWidth);
        Assert.Equal([0.5, 0], back.GameSource.Grid.Pivot);

        doc.GameSource!.Grid = null;
        Assert.DoesNotContain("\"grid\"", Lightbox.Core.Serialization.DocJson.Serialize(doc));
    }

    // ---- growing ----------------------------------------------------------------------

    [Fact]
    public void TheFirstWriteBackAddsOneSpriteInTheFirstCellAndKeysIt()
    {
        using var p = Game();
        var doc = Create(p);
        Ink(doc, 0, 0);
        var plan = Plan(p, doc);

        var added = Assert.Single(plan.Cells, c => c.Added);
        Assert.Equal(GameWriteBackStatus.Ready, added.Status);
        Assert.Equal("Walk_0", added.Name);
        Assert.Equal(GameTimingStatus.Ready, plan.Timing.Status);
        GameLinkWriteBack.Write(doc, plan, Options());

        var s = Assert.Single(Meta(p).Slices);
        Assert.Equal(("Walk_0", 0, 0, 16, 24, 0.5, 0.0), (s.Name, s.UnityX, s.UnityY, s.Width, s.Height, s.PivotX, s.PivotY));
        Assert.Equal((16, 24), Size(p));
        Assert.Equal([(0, 1, s.InternalId)], Keys(p));
        using (var bmp = Read(p, Sheet))
        {
            Assert.Equal(SKColors.Black, bmp.GetPixel(0, 0));   // the dot stays top-left: no flip
            Assert.Equal(Colours[0], bmp.GetPixel(8, 12));
        }
        Assert.Equal(s.InternalId, doc.GameSource!.Tracks[0].Frames.Single().Sprite);
    }

    /// <summary>The MVP's acceptance in miniature: 1, then 3, then 5 frames with a changed hold.</summary>
    [Fact]
    public void GrowingFromOneToThreeToFiveKeepsEveryEarlierSpriteWhereItWas()
    {
        using var p = Game();
        var doc = Create(p);
        Ink(doc, 0, 0);
        WriteBack(p, doc);
        var first = Meta(p).Slices.Single();
        var firstPixels = Pixels(p, first);

        Ink(doc, AddDrawing(doc, hold: 2), 1);
        Ink(doc, AddDrawing(doc), 2);
        WriteBack(p, doc);
        var three = Meta(p).Slices;
        Assert.Equal(3, three.Count);
        Assert.Equal(first, three.Single(s => s.Name == "Walk_0") with { Top = first.Top });
        Assert.Equal(firstPixels, Pixels(p, three.Single(s => s.Name == "Walk_0")));
        Assert.Equal([(0, 1, three[0].InternalId), (1, 2, three[1].InternalId), (3, 1, three[2].InternalId)], Keys(p));

        Ink(doc, AddDrawing(doc), 3);
        Ink(doc, AddDrawing(doc, hold: 3), 4);
        // ...and the first drawing now holds for two frames.
        Drawing(doc).Cels.Insert(1, new Cel());
        doc.Scene.FrameCount++;
        WriteBack(p, doc);
        var five = Meta(p).Slices;
        Assert.Equal(5, five.Count);
        foreach (var before in three)
        {
            var after = five.Single(s => s.Name == before.Name);
            Assert.Equal(before.InternalId, after.InternalId);
            Assert.Equal((before.UnityX, before.UnityY, before.Width, before.Height, before.PivotX, before.PivotY),
                (after.UnityX, after.UnityY, after.Width, after.Height, after.PivotX, after.PivotY));
        }
        Assert.Equal(firstPixels, Pixels(p, five.Single(s => s.Name == "Walk_0")));
        Assert.Equal([(0, 2, five[0].InternalId), (2, 2, five[1].InternalId), (4, 1, five[2].InternalId),
            (5, 1, five[3].InternalId), (6, 3, five[4].InternalId)], Keys(p));
    }

    /// <summary>
    /// Past a full row the sheet grows a row on top: in the PNG every old row
    /// moves down by one cell, and in Unity's numbers nothing moves at all.
    /// </summary>
    [Fact]
    public void PastAFullRowTheSheetGrowsUpwardAndNoRectMoves()
    {
        using var p = Game();
        var doc = Create(p, Spec(cellW: 1024, cellH: 8));   // two cells to a row
        Ink(doc, 0, 0);
        Ink(doc, AddDrawing(doc), 1);
        WriteBack(p, doc);
        Assert.Equal((2048, 8), Size(p));
        var row = Meta(p).Slices.ToDictionary(s => s.Name);
        var pixels = row.Values.ToDictionary(s => s.Name, s => Pixels(p, s));

        Ink(doc, AddDrawing(doc), 2);
        WriteBack(p, doc);

        Assert.Equal((2048, 16), Size(p));
        var grown = Meta(p).Slices.ToDictionary(s => s.Name);
        Assert.Equal((0, 8), (grown["Walk_2"].UnityX, grown["Walk_2"].UnityY));   // the new row is on top...
        Assert.Equal(0, grown["Walk_2"].Top);
        foreach (var (name, s) in row)
        {
            Assert.Equal((s.InternalId, s.UnityX, s.UnityY), (grown[name].InternalId, grown[name].UnityX, grown[name].UnityY));
            Assert.Equal(s.Top + 8, grown[name].Top);                                  // ...and the old one moved down in the PNG
            Assert.Equal(pixels[name], Pixels(p, grown[name]));
        }
        using var bmp = Read(p, Sheet);
        Assert.Equal(0, bmp.GetPixel(1500, 4).Alpha);   // the free cell on top is transparent
    }

    [Fact]
    public void ANewCellPaintedOffItsRectIsCaughtByTheProofAndNothingIsWritten()
    {
        using var p = Game();
        var doc = Create(p, Spec(cellW: 1024, cellH: 8));
        Ink(doc, 0, 0);
        Ink(doc, AddDrawing(doc), 1);
        WriteBack(p, doc);
        Ink(doc, AddDrawing(doc), 2);
        var plan = Plan(p, doc);
        var before = new[] { Sheet, Sheet + ".meta", Clip }.Select(f => Bytes(p, f)).ToList();

        var e = Assert.Throws<GameWriteBackException>(() => GameLinkWriteBack.Write(doc, plan,
            Options() with { PaintAt = r => SKRectI.Create(r.Left + 1, r.Top, r.Width, r.Height) }));

        Assert.Contains("nothing was written", e.Message);
        Assert.Empty(e.Replaced);
        Assert.Equal(before, new[] { Sheet, Sheet + ".meta", Clip }.Select(f => Bytes(p, f)).ToList());
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(p.Root, "Assets", "Hero"), ".*"));
    }

    [Fact]
    public void AnEmptyNewDrawingIsABlankKeyNotASprite()
    {
        using var p = Game();
        var doc = Create(p);
        Ink(doc, 0, 0);
        AddDrawing(doc);
        Ink(doc, AddDrawing(doc), 2);
        WriteBack(p, doc);

        var sprites = Meta(p).Slices;
        Assert.Equal(2, sprites.Count);
        Assert.Equal([(0, 1, sprites[0].InternalId), (1, 1, 0L), (2, 1, sprites[1].InternalId)], Keys(p));
    }

    [Fact]
    public void ASpriteAddedInUnityAfterThePreviewStopsTheWriteAndNothingChanges()
    {
        using var p = Game();
        var doc = Create(p);
        Ink(doc, 0, 0);
        var plan = Plan(p, doc);
        var metaPath = Path.Combine(p.Root, Sheet + ".meta");
        var edited = UnityTextureMetaWriter.WithSprites(File.ReadAllText(metaPath), "m", "Walk",
            [new UnitySpriteRect("Mine", 0, 0, 16, 24, 0.5, 0.5)]).Text;
        File.WriteAllText(metaPath, edited);
        var before = new[] { Sheet, Sheet + ".meta", Clip }.Select(f => Bytes(p, f)).ToList();

        var e = Assert.Throws<GameWriteBackException>(() => GameLinkWriteBack.Write(doc, plan, Options()));

        Assert.Contains("changed since the preview", e.Message);
        Assert.Equal(before, new[] { Sheet, Sheet + ".meta", Clip }.Select(f => Bytes(p, f)).ToList());
    }

    /// <summary>
    /// The renames run PNG, .meta, .anim. A .meta held open stops the write
    /// after the PNG landed: the old .meta still describes the old sprites in
    /// the taller texture, the record knows the PNG grew, and the next
    /// write-back finishes the job.
    /// </summary>
    [Fact]
    public void AWriteStoppedAfterThePngLandedLeavesTheGameWholeAndTheNextOneFinishes()
    {
        // Windows refuses to replace a file another process holds open; that is
        // the only way to make a rename fail on demand. Linux replaces it anyway.
        if (!OperatingSystem.IsWindows()) return;
        using var p = Game();
        var doc = Create(p, Spec(cellW: 1024, cellH: 8));
        Ink(doc, 0, 0);
        Ink(doc, AddDrawing(doc), 1);
        WriteBack(p, doc);
        var old = Meta(p).Slices;
        Ink(doc, AddDrawing(doc), 2);
        var plan = Plan(p, doc);

        GameWriteBackException stopped;
        using (new FileStream(Path.Combine(p.Root, Sheet + ".meta"), FileMode.Open, FileAccess.Read, FileShare.Read))
            stopped = Assert.Throws<GameWriteBackException>(() => GameLinkWriteBack.Write(doc, plan, Options()));

        Assert.Equal([Sheet], stopped.Replaced);
        Assert.Equal((2048, 16), Size(p));
        Assert.Equal(old.Select(s => (s.Name, s.InternalId, s.UnityX, s.UnityY)), Meta(p).Slices.Select(s => (s.Name, s.InternalId, s.UnityX, s.UnityY)));
        Assert.Equal(2, Keys(p).Count);

        WriteBack(p, doc);
        Assert.Equal(3, Meta(p).Slices.Count);
        Assert.Equal(3, Keys(p).Count);
    }

    /// <summary>
    /// The sensitivity review's block: growing wrote every old sprite fresh,
    /// so a physics shape, a 9-slice border or a rig set in Unity was reset
    /// without a word. Every line of an old sprite's entry must come through.
    /// </summary>
    [Fact]
    public void GrowingKeepsEverythingSetOnAnOldSpriteInUnity()
    {
        using var p = Game();
        var doc = Create(p);
        Ink(doc, 0, 0);
        WriteBack(p, doc);
        var metaPath = Path.Combine(p.Root, Sheet + ".meta");
        var authored = File.ReadAllText(metaPath)
            .Replace("      border: {x: 0, y: 0, z: 0, w: 0}", "      border: {x: 2, y: 3, z: 2, w: 1}")
            .Replace("      physicsShape: []\n      tessellationDetail: 0",
                "      physicsShape:\n      - - {x: -4, y: 0}\n        - {x: 4, y: 0}\n        - {x: 0, y: 9}\n      tessellationDetail: 0")
            .Replace("      customData: \n", "      customData: hitbox\n");
        Assert.Contains("physicsShape:\n      - - {x: -4", authored);
        File.WriteAllText(metaPath, authored);
        string Walk0(string text) => UnityTextureMetaWriter.SpriteItems(text)["Walk_0"];
        var before = Walk0(authored);

        Ink(doc, AddDrawing(doc), 1);
        WriteBack(p, doc);

        Assert.Equal(before, Walk0(File.ReadAllText(metaPath)));
        Assert.Equal(2, Meta(p).Slices.Count);
    }

    /// <summary>
    /// The .meta landed and the clip's rename was refused: the new sprite is in
    /// the sheet with no key. The next write-back keys it, and mints nothing again.
    /// </summary>
    [Fact]
    public void AWriteStoppedAfterTheMetaLandedKeysItsSpritesNextTimeWithoutMintingThemAgain()
    {
        // Windows refuses to replace a file another process holds open; that is
        // the only way to make a rename fail on demand. Linux replaces it anyway.
        if (!OperatingSystem.IsWindows()) return;
        using var p = Game();
        var doc = Create(p);
        Ink(doc, 0, 0);
        var plan = Plan(p, doc);

        GameWriteBackException stopped;
        using (new FileStream(Path.Combine(p.Root, Clip), FileMode.Open, FileAccess.Read, FileShare.Read))
            stopped = Assert.Throws<GameWriteBackException>(() => GameLinkWriteBack.Write(doc, plan, Options()));
        Assert.Equal([Sheet, Sheet + ".meta"], stopped.Replaced);
        var minted = Meta(p).Slices.Single();
        Assert.Equal([(0, 1, 0L)], Keys(p));

        var again = Plan(p, doc);
        Assert.DoesNotContain(again.Cells, c => c.Added);
        GameLinkWriteBack.Write(doc, again, Options());

        Assert.Equal(minted, Meta(p).Slices.Single());
        Assert.Equal([(0, 1, minted.InternalId)], Keys(p));
        Assert.All(doc.GameSource!.Tracks[0].Frames, f => Assert.Null(f.Unkeyed));
    }

    [Fact]
    public void AHostileGridRecordIsRefusedBeforeAnythingIsRead()
    {
        using var p = Game();
        var doc = Create(p);
        Ink(doc, 0, 0);
        var grid = doc.GameSource!.Grid!;

        grid.Texture = null!;
        Assert.Contains("link record is damaged", Plan(p, doc).Refused);
        grid.Texture = Meta(p).Guid;
        grid.Pivot = [0.5, 2];
        Assert.Contains("link record is damaged", Plan(p, doc).Refused);
        grid.Pivot = [0.5, 0];

        // A record that shows another sheet's sprite: its sheet is not one New game clip made.
        doc.GameSource.Tracks[0].Frames.Add(new GameSourceFrame { Start = 5, Texture = Atlas, Sprite = 201 });
        Assert.Contains("another sheet", Plan(p, doc).Refused);
        Assert.False(Plan(p, doc).CanWrite);
    }

    /// <summary>
    /// Q318 bound to the disk, not only to the record: a sheet without New game
    /// clip's marker in its .meta never grows, however the document names it.
    /// </summary>
    [Fact]
    public void ASheetWithoutNewGameClipsMarkerDoesNotGrow()
    {
        using var p = Game();
        var doc = Create(p);
        Ink(doc, 0, 0);
        var metaPath = Path.Combine(p.Root, Sheet + ".meta");
        File.WriteAllText(metaPath, File.ReadAllText(metaPath).Replace($"  userData: {UnityNewClip.SheetMarker}\n", "  userData: \n"));

        var plan = Plan(p, doc);

        Assert.Contains("not made by New game clip", plan.Refused);
        Assert.False(plan.CanWrite);
    }

    [Fact]
    public void ASheetUnityWouldScaleDownOrRescaleIsNotGrown()
    {
        using var p = Game();
        var doc = Create(p, Spec(cellW: 1024, cellH: 8));
        Ink(doc, 0, 0);
        Ink(doc, AddDrawing(doc), 1);
        WriteBack(p, doc);
        Ink(doc, AddDrawing(doc), 2);   // grows to 2048×16
        Assert.True(Plan(p, doc).CanWrite, Why(Plan(p, doc)));
        var metaPath = Path.Combine(p.Root, Sheet + ".meta");
        var meta = File.ReadAllText(metaPath);

        // The artist lowered Max Size in Unity: growing past it would scale the whole sheet down.
        File.WriteAllText(metaPath, meta.Replace("    maxTextureSize: 16384\n", "    maxTextureSize: 1024\n"));
        Assert.Contains("Max Size of 1024", Plan(p, doc).Refused);

        // Rescaled to a power of two, every rect would move.
        File.WriteAllText(metaPath, meta.Replace("  nPOTScale: 0\n", "  nPOTScale: 1\n"));
        Assert.Contains("power of two", Plan(p, doc).Refused);
    }

    [Fact]
    public void AnOrdinaryClipStillReportsANewDrawingAsNotWritten()
    {
        using var p = Hero();
        var doc = Open(p);
        Assert.Null(doc.GameSource!.Grid);
        var layer = doc.Scene.Layers.First(l => l.Id == doc.GameSource.Tracks[0].DrawingLayerId);
        layer.Cels.Add(new Cel { Frame = new Frame() });
        doc.Scene.FrameCount++;
        foreach (var l in doc.Scene.Layers) while (l.Cels.Count < doc.Scene.FrameCount) l.Cels.Add(new Cel());
        Fill(doc, doc.Scene.FrameCount - 1, SKRectI.Create(0, 0, 4, 4), SKColors.Red);

        var plan = Plan(p, doc);
        Assert.Equal(GameTimingStatus.NotWritten, plan.Timing.Status);
        Assert.Contains("no sprite for it", plan.Timing.Reason);
        Assert.DoesNotContain(plan.Cells, c => c.Added);
    }
}
