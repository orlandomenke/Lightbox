using Lightbox.App.Services;
using Lightbox.Core.Documents;
using Lightbox.Import.Unity;
using SkiaSharp;
using static Lightbox.Raster.Tests.UnityFixture;

namespace Lightbox.App.Tests;

/// <summary>
/// Writing a document's drawings back over the sprites it came from (Q300, step 3
/// of docs/DESIGN-unity-link.md). The owner's condition: on a shared sheet each
/// frame overwrites exactly its own sprite and nothing else.
/// </summary>
public class GameLinkWriteBackTests : IDisposable
{
    internal static readonly string Atlas = Guid(2);
    internal static readonly SKColor Ink = new(255, 0, 255, 255);

    private readonly string _backups = Path.Combine(Path.GetTempPath(), "lightbox-wb-" + System.Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_backups, recursive: true); } catch (DirectoryNotFoundException) { }
    }

    private GameWriteBackOptions Options(bool clip = false) => new() { BackupDirectory = _backups, ClipOverflow = clip };

    internal sealed record Cell(string Name, long Id, int X, int Y, int W, int H, SKColor Fill);

    internal static readonly Cell[] HeroCells =
    [
        new("Hero_1", 201, 0, 0, 40, 60, new SKColor(200, 0, 0, 255)),
        new("Hero_2", 202, 50, 30, 70, 50, new SKColor(0, 0, 200, 255)),
        new("Hero_3", 203, 130, 0, 21, 33, new SKColor(200, 200, 0, 255)),
        // On the sheet, used by no clip: a neighbour that must survive untouched.
        new("Other", 299, 0, 70, 30, 30, new SKColor(0, 160, 0, 255)),
    ];

    internal static byte[] AtlasPng(int w, int h, IEnumerable<Cell> cells)
    {
        using var bmp = new SKBitmap(new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        bmp.Erase(new SKColor(10, 20, 30, 40)); // not transparent, so a cleared gap would show
        foreach (var c in cells)
        {
            var top = h - c.Y - c.H;
            for (var y = top; y < top + c.H; y++)
                for (var x = c.X; x < c.X + c.W; x++)
                    bmp.SetPixel(x, y, c.Fill);
        }
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    internal static Project Hero(params Key[] keys)
    {
        var p = new Project();
        p.Write("Assets/Hero.png", AtlasPng(160, 100, HeroCells));
        p.Write("Assets/Hero.png.meta", MultipleMeta(Atlas, 100,
            HeroCells.Select(c => new Sprite(c.Name, c.Id, c.X, c.Y, c.W, c.H, Alignment: 7)).ToArray()));
        p.Clip("Assets/Hero/Run.anim", Anim("Run", 12, true, 6 / 12.0,
            [new Track("", keys.Length > 0 ? keys : [new Key(0, Atlas, 201), new Key(2 / 12.0, Atlas, 202), new Key(3 / 12.0, Atlas, 203)])]), 1);
        return p;
    }

    internal static Doc Open(Project p)
    {
        var index = UnityProjectScanner.Scan(p.Root);
        return UnityClipImport.Open(index, index.Clips.First(c => c.RelativePath.EndsWith("Run.anim"))).Document;
    }

    private GameWriteBackPlan Plan(Project p, Doc doc, bool clip = false) =>
        GameLinkWriteBack.Plan(doc, UnityProjectScanner.Scan(p.Root), Options(clip));

    internal static GameSourceFrame Record(Doc doc, long sprite) =>
        doc.GameSource!.Tracks[0].Frames.First(f => f.Sprite == sprite);

    /// <summary>Where a sprite's cell sits on the canvas.</summary>
    internal static SKRectI OnCanvas(Doc doc, long sprite)
    {
        var r = Record(doc, sprite);
        return SKRectI.Create(r.CanvasOffset![0], r.CanvasOffset[1], r.Cell![2], r.Cell[3]);
    }

    /// <summary>Paints on the drawing layer's drawing at <paramref name="frame"/>.</summary>
    internal static void Draw(Doc doc, int frame, Action<SKCanvas> paint)
    {
        var layer = doc.Scene.Layers.First(l => l.Id == doc.GameSource!.Tracks[0].DrawingLayerId);
        var f = layer.Cels[frame].Frame ?? throw new InvalidOperationException($"no drawing starts at {frame}");
        using var bmp = new SKBitmap(new SKImageInfo(doc.Scene.Width, doc.Scene.Height, SKColorType.Rgba8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(bmp))
        {
            canvas.Clear(SKColors.Transparent);
            if (f.PngBase64 is { } old)
            {
                using var prior = Lightbox.Raster.PngCodec.Decode(old);
                canvas.DrawBitmap(prior, 0, 0);
            }
            paint(canvas);
        }
        f.PngBase64 = Lightbox.Raster.PngCodec.Encode(bmp);
    }

    internal static void Fill(Doc doc, int frame, SKRectI r, SKColor c) =>
        Draw(doc, frame, canvas => canvas.DrawRect(SKRect.Create(r.Left, r.Top, r.Width, r.Height), new SKPaint { Color = c }));

    internal static SKBitmap Read(Project p, string rel = "Assets/Hero.png")
    {
        using var codec = SKCodec.Create(Path.Combine(p.Root, rel));
        var info = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        var bmp = new SKBitmap(info);
        Assert.Equal(SKCodecResult.Success, codec.GetPixels(info, bmp.GetPixels()));
        return bmp;
    }

    /// <summary>A sprite's cell in the texture, top-left pixels, from the fixture.</summary>
    internal static SKRectI InTexture(long id)
    {
        var c = HeroCells.Single(c => c.Id == id);
        return SKRectI.Create(c.X, 100 - c.Y - c.H, c.W, c.H);
    }

    internal static byte[] Bytes(Project p, string rel) => File.ReadAllBytes(Path.Combine(p.Root, rel));

    // ---- the promise ---------------------------------------------------------

    [Fact]
    public void AWriteBackLeavesEveryPixelOutsideItsCellsUntouched()
    {
        using var p = Hero();
        var doc = Open(p);
        using var before = Read(p);
        Fill(doc, 0, OnCanvas(doc, 201), Ink);

        var plan = Plan(p, doc);
        Assert.True(plan.CanWrite, string.Join("; ", plan.Cells.Select(c => $"{c.Name}:{c.Status}:{c.Reason}")));
        GameLinkWriteBack.Write(doc, plan, Options());

        using var after = Read(p);
        var target = InTexture(201);
        var changedOutside = 0;
        for (var y = 0; y < after.Height; y++)
            for (var x = 0; x < after.Width; x++)
            {
                if (target.Contains(x, y)) Assert.Equal(Ink, after.GetPixel(x, y));
                else if (after.GetPixel(x, y) != before.GetPixel(x, y)) changedOutside++;
            }
        Assert.Equal(0, changedOutside);
    }

    [Fact]
    public void TheCellIsClearedThenPaintedSoUndrawnPartsAreTransparent()
    {
        // The placeholder is reference and pinned out: it must not leak into the cell.
        using var p = Hero();
        var doc = Open(p);
        var cell = OnCanvas(doc, 201);
        Fill(doc, 0, SKRectI.Create(cell.Left, cell.Top, cell.Width / 2, cell.Height), Ink);

        GameLinkWriteBack.Write(doc, Plan(p, doc), Options());

        using var after = Read(p);
        var t = InTexture(201);
        Assert.Equal(Ink, after.GetPixel(t.Left, t.Top));
        Assert.Equal(0, after.GetPixel(t.Right - 1, t.Bottom - 1).Alpha);
    }

    [Fact]
    public void AChangedGameFileStopsTheWriteBack()
    {
        using var p = Hero();
        var doc = Open(p);
        Fill(doc, 0, OnCanvas(doc, 201), Ink);

        // Someone edits the very cell in Unity's image editor after the clip was opened.
        using (var edited = Read(p))
        {
            var t = InTexture(201);
            edited.SetPixel(t.Left + 3, t.Top + 3, SKColors.White);
            using var img = SKImage.FromBitmap(edited);
            p.Write("Assets/Hero.png", img.Encode(SKEncodedImageFormat.Png, 100).ToArray());
        }
        var bytes = Bytes(p, "Assets/Hero.png");

        var plan = Plan(p, doc);
        var hero1 = plan.Cells.Single(c => c.Sprite == 201);
        Assert.Equal(GameWriteBackStatus.Stale, hero1.Status);
        Assert.Contains("changed", hero1.Reason);
        Assert.False(plan.CanWrite);
        Assert.Throws<GameWriteBackException>(() => GameLinkWriteBack.Write(doc, plan, Options()));
        Assert.Equal(bytes, Bytes(p, "Assets/Hero.png"));
    }

    [Fact]
    public void AFileChangedBetweenThePreviewAndTheWriteStillStopsIt()
    {
        using var p = Hero();
        var doc = Open(p);
        Fill(doc, 0, OnCanvas(doc, 201), Ink);
        var plan = Plan(p, doc);
        Assert.True(plan.CanWrite);

        using (var edited = Read(p))
        {
            var t = InTexture(201);
            edited.SetPixel(t.Left, t.Top, SKColors.White);
            using var img = SKImage.FromBitmap(edited);
            p.Write("Assets/Hero.png", img.Encode(SKEncodedImageFormat.Png, 100).ToArray());
        }
        var bytes = Bytes(p, "Assets/Hero.png");

        var e = Assert.Throws<GameWriteBackException>(() => GameLinkWriteBack.Write(doc, plan, Options()));
        Assert.Contains("Hero_1", e.Message);
        Assert.Equal(bytes, Bytes(p, "Assets/Hero.png"));
    }

    [Fact]
    public void AResliceBetweenThePreviewAndTheWriteStillStopsIt()
    {
        // The old cell's pixels are untouched by a re-slice, so the hash cannot
        // see it: the write must look at the slicing again.
        using var p = Hero();
        var doc = Open(p);
        Fill(doc, 0, OnCanvas(doc, 201), Ink);
        var plan = Plan(p, doc);
        Assert.True(plan.CanWrite);
        p.Write("Assets/Hero.png.meta", MultipleMeta(Atlas, 100,
            HeroCells.Select(c => new Sprite(c.Name, c.Id, c.X, c.Y, c.Id == 201 ? c.W - 4 : c.W, c.H, Alignment: 7)).ToArray()));
        var bytes = Bytes(p, "Assets/Hero.png");

        var e = Assert.Throws<GameWriteBackException>(() => GameLinkWriteBack.Write(doc, plan, Options()));
        Assert.Contains("sliced", e.Message);
        Assert.Empty(e.Replaced);
        Assert.Equal(bytes, Bytes(p, "Assets/Hero.png"));
    }

    [Fact]
    public void ARenameRefusedPartWayLeavesTheRecordMatchingWhatLanded()
    {
        // Windows refuses to replace a file another process holds open; that is
        // the only way to make the second of two renames fail on demand.
        if (!OperatingSystem.IsWindows()) return;
        var fx = Guid(3);
        using var p = new Project();
        p.Write("Assets/Hero.png", AtlasPng(160, 100, HeroCells));
        p.Write("Assets/Hero.png.meta", MultipleMeta(Atlas, 100,
            HeroCells.Select(c => new Sprite(c.Name, c.Id, c.X, c.Y, c.W, c.H, Alignment: 7)).ToArray()));
        p.Write("Assets/Fx.png", AtlasPng(160, 100, HeroCells));
        p.Write("Assets/Fx.png.meta", MultipleMeta(fx, 100, new Sprite("Fx_1", 401, 0, 0, 40, 60, Alignment: 7)));
        p.Clip("Assets/Hero/Run.anim", Anim("Run", 12, true, 4 / 12.0,
            [new Track("", new Key(0, Atlas, 201), new Key(2 / 12.0, fx, 401))]), 1);
        var doc = Open(p);
        Fill(doc, 0, OnCanvas(doc, 201), Ink);
        Fill(doc, 2, OnCanvas(doc, 401), Ink);
        var plan = Plan(p, doc);
        Assert.True(plan.CanWrite);

        GameWriteBackException e;
        using (new FileStream(Path.Combine(p.Root, "Assets/Fx.png"), FileMode.Open, FileAccess.Read, FileShare.Read))
            e = Assert.Throws<GameWriteBackException>(() => GameLinkWriteBack.Write(doc, plan, Options()));

        Assert.Equal(["Assets/Hero.png"], e.Replaced);
        Assert.Contains("part-way", e.Message);
        // The record now agrees with disk for both: Hero's new cell, Fx's untouched one.
        var reopened = Open(p);
        Assert.Equal(Record(reopened, 201).SourceHash, Record(doc, 201).SourceHash);
        Assert.Equal(Record(reopened, 401).SourceHash, Record(doc, 401).SourceHash);
        var again = Plan(p, doc);
        Assert.Equal(GameWriteBackStatus.Ready, again.Cells.Single(c => c.Sprite == 401).Status);
        Assert.Empty(Directory.GetFiles(Path.Combine(p.Root, "Assets"), ".*"));
    }

    [Fact]
    public void AnEditElsewhereOnTheSheetIsKeptNotReverted()
    {
        // Write-back starts from the file as it is now, not as it was opened.
        using var p = Hero();
        var doc = Open(p);
        Fill(doc, 0, OnCanvas(doc, 201), Ink);
        var other = InTexture(299);
        using (var edited = Read(p))
        {
            edited.SetPixel(other.Left + 1, other.Top + 1, SKColors.White);
            using var img = SKImage.FromBitmap(edited);
            p.Write("Assets/Hero.png", img.Encode(SKEncodedImageFormat.Png, 100).ToArray());
        }

        GameLinkWriteBack.Write(doc, Plan(p, doc), Options());

        using var after = Read(p);
        Assert.Equal(SKColors.White, after.GetPixel(other.Left + 1, other.Top + 1));
    }

    [Fact]
    public void AWrongRectIsCaughtByTheProofAndNothingIsWritten()
    {
        using var p = Hero();
        var doc = Open(p);
        Fill(doc, 0, OnCanvas(doc, 201), Ink);
        var plan = Plan(p, doc);
        var bytes = Bytes(p, "Assets/Hero.png");
        var files = Directory.GetFiles(p.Root, "*", SearchOption.AllDirectories).Order().ToList();

        // Paint one pixel to the right of where the plan says: a neighbour's column changes.
        var wrong = Options() with { PaintAt = r => SKRectI.Create(r.Left + 1, r.Top, r.Width, r.Height) };
        var e = Assert.Throws<GameWriteBackException>(() => GameLinkWriteBack.Write(doc, plan, wrong));

        Assert.Contains("outside", e.Message);
        Assert.Equal(bytes, Bytes(p, "Assets/Hero.png"));
        Assert.Equal(files, Directory.GetFiles(p.Root, "*", SearchOption.AllDirectories).Order().ToList());
        Assert.Equal(Record(doc, 201).SourceHash, Record(Open(p), 201).SourceHash);
    }

    [Fact]
    public void AFrameNotDrawnYetLeavesTheGameAsItIs()
    {
        using var p = Hero();
        var doc = Open(p);
        using var before = Read(p);
        Fill(doc, 0, OnCanvas(doc, 201), Ink);

        var plan = Plan(p, doc);
        Assert.Equal(GameWriteBackStatus.NotDrawn, plan.Cells.Single(c => c.Sprite == 202).Status);
        Assert.Equal(GameWriteBackStatus.NotDrawn, plan.Cells.Single(c => c.Sprite == 203).Status);
        GameLinkWriteBack.Write(doc, plan, Options());

        using var after = Read(p);
        foreach (var id in new long[] { 202, 203 })
        {
            var t = InTexture(id);
            Assert.Equal(before.GetPixel(t.MidX, t.MidY), after.GetPixel(t.MidX, t.MidY));
        }
    }

    [Fact]
    public void NothingDrawnAnywhereIsNothingToWrite()
    {
        using var p = Hero();
        var plan = Plan(p, Open(p));
        Assert.False(plan.CanWrite);
        Assert.All(plan.Cells, c => Assert.Equal(GameWriteBackStatus.NotDrawn, c.Status));
    }

    // ---- what the artist is told -------------------------------------------

    [Fact]
    public void InkPastTheCellIsFlaggedRatherThanClippedSilently()
    {
        using var p = Hero();
        var doc = Open(p);
        var cell = OnCanvas(doc, 201);
        Fill(doc, 0, SKRectI.Create(cell.Left - 14, cell.Top, cell.Width + 14, cell.Height), Ink);

        var plan = Plan(p, doc);
        var hero1 = plan.Cells.Single(c => c.Sprite == 201);
        Assert.Equal(GameWriteBackStatus.Overflow, hero1.Status);
        Assert.Equal(14, hero1.Overflow.Left);
        Assert.Equal((0, 0, 0), (hero1.Overflow.Top, hero1.Overflow.Right, hero1.Overflow.Bottom));
        Assert.Contains("14 px past its cell on the left", hero1.Reason);
        Assert.False(plan.CanWrite);
    }

    [Fact]
    public void ClippingIsTheArtistsChoiceAndKeepsOnlyTheCell()
    {
        using var p = Hero();
        var doc = Open(p);
        using var before = Read(p);
        var cell = OnCanvas(doc, 201);
        Fill(doc, 0, SKRectI.Create(cell.Left, cell.Top - 5, cell.Width + 30, cell.Height + 5), Ink);

        var plan = Plan(p, doc, clip: true);
        Assert.True(plan.CanWrite);
        GameLinkWriteBack.Write(doc, plan, Options(clip: true));

        using var after = Read(p);
        var t = InTexture(201);
        Assert.Equal(Ink, after.GetPixel(t.Right - 1, t.Top));
        Assert.Equal(before.GetPixel(t.Right, t.Top), after.GetPixel(t.Right, t.Top));
    }

    [Fact]
    public void ASpriteShownTwiceWithTwoDifferentDrawingsIsAConflict()
    {
        using var p = Hero(new Key(0, Atlas, 201), new Key(2 / 12.0, Atlas, 202), new Key(4 / 12.0, Atlas, 201));
        var doc = Open(p);
        var cell = OnCanvas(doc, 201);
        Fill(doc, 0, cell, Ink);
        Fill(doc, 4, cell, SKColors.Cyan);

        var plan = Plan(p, doc);
        var hero1 = plan.Cells.Single(c => c.Sprite == 201);
        Assert.Equal(GameWriteBackStatus.Conflict, hero1.Status);
        Assert.Equal([0, 4], hero1.Frames);
        Assert.False(plan.CanWrite);
    }

    [Fact]
    public void ASpriteShownTwiceWithTheSameDrawingIsWrittenOnce()
    {
        using var p = Hero(new Key(0, Atlas, 201), new Key(2 / 12.0, Atlas, 202), new Key(4 / 12.0, Atlas, 201));
        var doc = Open(p);
        var cell = OnCanvas(doc, 201);
        Fill(doc, 0, cell, Ink);
        Fill(doc, 4, cell, Ink);

        var plan = Plan(p, doc);
        Assert.Equal(GameWriteBackStatus.Ready, plan.Cells.Single(c => c.Sprite == 201).Status);
        Assert.True(plan.CanWrite);
    }

    [Fact]
    public void ASpriteAnotherClipAlsoShowsIsNamed()
    {
        using var p = Hero();
        p.Clip("Assets/Hero/Dash.anim", Anim("Dash", 12, true, 2 / 12.0, [new Track("", new Key(0, Atlas, 201))]), 2);
        var doc = Open(p);
        Fill(doc, 0, OnCanvas(doc, 201), Ink);

        var hero1 = Plan(p, doc).Cells.Single(c => c.Sprite == 201);
        Assert.Equal(["Assets/Hero/Dash.anim"], hero1.SharedWith);
    }

    // ---- refusals --------------------------------------------------------------

    [Fact]
    public void AResizedCanvasIsRefusedRatherThanLandingEveryFrameShifted()
    {
        using var p = Hero();
        var doc = Open(p);
        Fill(doc, 0, OnCanvas(doc, 201), Ink);
        doc.Scene.Width += 10;

        var plan = Plan(p, doc);
        Assert.NotNull(plan.Refused);
        Assert.False(plan.CanWrite);
    }

    [Fact]
    public void ACellResliceSinceOpeningStopsIt()
    {
        using var p = Hero();
        var doc = Open(p);
        Fill(doc, 0, OnCanvas(doc, 201), Ink);
        p.Write("Assets/Hero.png.meta", MultipleMeta(Atlas, 100,
            HeroCells.Select(c => new Sprite(c.Name, c.Id, c.Id == 201 ? c.X + 2 : c.X, c.Y, c.W, c.H, Alignment: 7)).ToArray()));

        var hero1 = Plan(p, doc).Cells.Single(c => c.Sprite == 201);
        Assert.Equal(GameWriteBackStatus.Stale, hero1.Status);
        Assert.Contains("sliced", hero1.Reason);
    }

    [Fact]
    public void ARecordNamingAnotherFileIsStaleNotFollowed()
    {
        // The record is the document's, and a document can be hostile: the file
        // written is the one the project's own guid map names, never the record's path.
        using var p = Hero();
        var doc = Open(p);
        Fill(doc, 0, OnCanvas(doc, 201), Ink);
        foreach (var f in doc.GameSource!.Tracks[0].Frames) f.TexturePath = "../../evil.png";

        var hero1 = Plan(p, doc).Cells.Single(c => c.Sprite == 201);
        Assert.Equal(GameWriteBackStatus.Stale, hero1.Status);
    }

    [Fact]
    public void ADamagedRecordIsRefusedRatherThanCrashingThePreview()
    {
        using var p = Hero();
        var doc = Open(p);
        Fill(doc, 0, OnCanvas(doc, 201), Ink);
        var hero2 = Record(doc, 202);
        hero2.Cell![0] = -5;
        hero2.SourceHash = null;   // a cell that is not written, but still read for its picture

        var plan = Plan(p, doc);
        Assert.NotNull(plan.Refused);
        Assert.False(plan.CanWrite);
    }

    [Fact]
    public void ACellThatOverlapsAnotherSpritesIsStoppedAndNamesIt()
    {
        using var p = Hero();
        var doc = Open(p);
        Fill(doc, 0, OnCanvas(doc, 201), Ink);
        // A sprite sliced over part of Hero_1's cell: writing Hero_1 would change it too.
        p.Write("Assets/Hero.png.meta", MultipleMeta(Atlas, 100,
            [.. HeroCells.Select(c => new Sprite(c.Name, c.Id, c.X, c.Y, c.W, c.H, Alignment: 7)),
             new Sprite("Overlap", 298, 30, 50, 15, 15, Alignment: 7)]));

        var hero1 = Plan(p, doc).Cells.Single(c => c.Sprite == 201);
        Assert.Equal(GameWriteBackStatus.Stale, hero1.Status);
        Assert.Contains("Overlap", hero1.Reason);
    }

    [Fact]
    public void ASliceTheReaderCouldNotUseStopsItBecauseItsOverlapCannotBeChecked()
    {
        using var p = Hero();
        var doc = Open(p);
        Fill(doc, 0, OnCanvas(doc, 201), Ink);
        // Runs past the texture's edge: the reader drops it, so the overlap check cannot see it.
        p.Write("Assets/Hero.png.meta", MultipleMeta(Atlas, 100,
            [.. HeroCells.Select(c => new Sprite(c.Name, c.Id, c.X, c.Y, c.W, c.H, Alignment: 7)),
             new Sprite("Unreadable", 297, 150, 0, 40, 40, Alignment: 7)]));

        var hero1 = Plan(p, doc).Cells.Single(c => c.Sprite == 201);
        Assert.Equal(GameWriteBackStatus.Stale, hero1.Status);
        Assert.Contains("cannot read", hero1.Reason);
    }

    [Fact]
    public void AGuidInTwoCasesIsOneSpriteNotACrash()
    {
        using var p = Hero(new Key(0, Atlas, 201), new Key(2 / 12.0, Atlas, 202), new Key(4 / 12.0, Atlas, 201));
        var doc = Open(p);
        var cell = OnCanvas(doc, 201);
        Fill(doc, 0, cell, Ink);
        Fill(doc, 4, cell, SKColors.Cyan);
        doc.GameSource!.Tracks[0].Frames.Last(f => f.Sprite == 201).Texture = Atlas.ToUpperInvariant();

        var hero1 = Plan(p, doc).Cells.Single(c => c.Sprite == 201);
        Assert.Equal(GameWriteBackStatus.Conflict, hero1.Status);
    }

    [Fact]
    public void ASecondWriteBackNeverReplacesTheFirstOnesBackup()
    {
        using var p = Hero();
        var doc = Open(p);
        var original = Bytes(p, "Assets/Hero.png");
        Fill(doc, 0, OnCanvas(doc, 201), Ink);
        var first = GameLinkWriteBack.Write(doc, Plan(p, doc), Options());
        Fill(doc, 2, OnCanvas(doc, 202), Ink);
        var second = GameLinkWriteBack.Write(doc, Plan(p, doc), Options());

        Assert.NotEqual(first.Backups.Single(), second.Backups.Single());
        Assert.Equal(original, File.ReadAllBytes(first.Backups.Single()));
    }

    [Fact]
    public void ATextureOpenedInexactlyIsNotRewritten()
    {
        using var p = new Project();
        // 8-bit grey: the row reader declines it, so it opens by a whole decode with no hash.
        using (var bmp = new SKBitmap(new SKImageInfo(32, 32, SKColorType.Gray8, SKAlphaType.Opaque)))
        {
            bmp.Erase(new SKColor(90, 90, 90));
            using var img = SKImage.FromBitmap(bmp);
            p.Write("Assets/Grey.png", img.Encode(SKEncodedImageFormat.Png, 100).ToArray());
        }
        p.Write("Assets/Grey.png.meta", MultipleMeta(Atlas, 100, new Sprite("G", 201, 0, 0, 32, 32, Alignment: 7)));
        p.Clip("Assets/G.anim", Anim("Run", 12, true, 1 / 12.0, [new Track("", new Key(0, Atlas, 201))]), 1);
        var index = UnityProjectScanner.Scan(p.Root);
        var doc = UnityClipImport.Open(index, index.Clips.Single()).Document;
        Fill(doc, 0, OnCanvas(doc, 201), Ink);

        var plan = GameLinkWriteBack.Plan(doc, UnityProjectScanner.Scan(p.Root), Options());
        Assert.Equal(GameWriteBackStatus.Skipped, plan.Cells.Single().Status);
        Assert.False(plan.CanWrite);
    }

    // ---- after the write -------------------------------------------------------

    [Fact]
    public void TheRecordFollowsTheWriteSoTheNextOneIsCheckedAgainstIt()
    {
        using var p = Hero();
        var doc = Open(p);
        Fill(doc, 0, OnCanvas(doc, 201), Ink);
        GameLinkWriteBack.Write(doc, Plan(p, doc), Options());

        // The record now holds the hash of what is on disk: reopening agrees.
        Assert.Equal(Record(Open(p), 201).SourceHash, Record(doc, 201).SourceHash);
        Fill(doc, 2, OnCanvas(doc, 202), Ink);
        var again = Plan(p, doc);
        Assert.True(again.CanWrite);
        Assert.Equal(GameWriteBackStatus.Ready, again.Cells.Single(c => c.Sprite == 201).Status);
    }

    [Fact]
    public void TheMetaAndClipAreNeverTouchedAndNothingIsLeftBehind()
    {
        using var p = Hero();
        var doc = Open(p);
        Fill(doc, 0, OnCanvas(doc, 201), Ink);
        var meta = Bytes(p, "Assets/Hero.png.meta");
        var anim = Bytes(p, "Assets/Hero/Run.anim");
        var files = Directory.GetFiles(p.Root, "*", SearchOption.AllDirectories).Order().ToList();

        GameLinkWriteBack.Write(doc, Plan(p, doc), Options());

        Assert.Equal(meta, Bytes(p, "Assets/Hero.png.meta"));
        Assert.Equal(anim, Bytes(p, "Assets/Hero/Run.anim"));
        Assert.Equal(files, Directory.GetFiles(p.Root, "*", SearchOption.AllDirectories).Order().ToList());
    }

    [Fact]
    public void TheOriginalIsCopiedOutsideTheProjectFirst()
    {
        using var p = Hero();
        var doc = Open(p);
        Fill(doc, 0, OnCanvas(doc, 201), Ink);
        var original = Bytes(p, "Assets/Hero.png");

        var result = GameLinkWriteBack.Write(doc, Plan(p, doc), Options());

        var backup = Assert.Single(result.Backups);
        Assert.StartsWith(_backups, backup);
        Assert.Equal(original, File.ReadAllBytes(backup));
        Assert.Equal(["Assets/Hero.png"], result.Textures);
    }

    [Fact]
    public void ASoftEdgeArrivesUnpremultipliedTheWayAPngStoresIt()
    {
        using var p = Hero();
        var doc = Open(p);
        var cell = OnCanvas(doc, 201);
        var half = new SKColor(255, 0, 0, 128);
        Fill(doc, 0, cell, half);

        GameLinkWriteBack.Write(doc, Plan(p, doc), Options());

        using var after = Read(p);
        var px = after.GetPixel(InTexture(201).MidX, InTexture(201).MidY);
        Assert.Equal(128, px.Alpha);
        Assert.InRange(px.Red, 253, 255); // premultiplied would be ~128
    }

    // ---- a sheet with no real transparency (Q312: keep the background) ----------

    /// <summary>
    /// The hero sheet with every pixel opaque: <paramref name="background"/> around
    /// the cells, encoded as RGB (colour type 2) or as RGBA whose alpha says nothing (6).
    /// Each figure sits inside its cell with background round it, as on a real
    /// sheet, so the corners (two of them inside cells) show the background.
    /// </summary>
    internal static byte[] OpaqueAtlasPng(bool rgb, Func<int, int, SKColor> background)
    {
        const int w = 160, h = 100, inset = 3;
        using var bmp = new SKBitmap(new SKImageInfo(w, h, SKColorType.Rgba8888, rgb ? SKAlphaType.Opaque : SKAlphaType.Unpremul));
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
                bmp.SetPixel(x, y, background(x, y));
        foreach (var c in HeroCells)
        {
            var top = h - c.Y - c.H;
            for (var y = top + inset; y < top + c.H - inset; y++)
                for (var x = c.X + inset; x < c.X + c.W - inset; x++)
                    bmp.SetPixel(x, y, c.Fill);
        }
        using var img = SKImage.FromBitmap(bmp);
        var png = img.Encode(SKEncodedImageFormat.Png, 100).ToArray();
        Assert.Equal(rgb ? 2 : 6, ColourType(png)); // the fixture is the kind it claims
        return png;
    }

    internal static Project OpaqueHero(bool rgb, Func<int, int, SKColor> background)
    {
        var p = Hero();
        p.Write("Assets/Hero.png", OpaqueAtlasPng(rgb, background));
        return p;
    }

    /// <summary>The PNG colour type from the header: 2 is RGB, 6 is RGBA.</summary>
    internal static int ColourType(byte[] png) => png[25];

    internal static readonly SKColor Paper = new(255, 255, 255, 255);

    private static SKColor Checker(int x, int y) =>
        ((x / 8) + (y / 8)) % 2 == 0 ? new SKColor(255, 255, 255) : new SKColor(204, 204, 204);

    [Fact]
    public void AnRgbSheetIsWrittenOntoItsBackgroundAndStaysRgb()
    {
        using var p = OpaqueHero(rgb: true, (_, _) => Paper);
        var doc = Open(p);
        using var before = Read(p);
        var cell = OnCanvas(doc, 201);
        Fill(doc, 0, SKRectI.Create(cell.Left, cell.Top, cell.Width / 2, cell.Height), Ink);

        var plan = Plan(p, doc);
        Assert.True(plan.CanWrite, string.Join("; ", plan.Cells.Select(c => $"{c.Name}:{c.Status}:{c.Reason}")));
        GameLinkWriteBack.Write(doc, plan, Options());

        Assert.Equal(2, ColourType(Bytes(p, "Assets/Hero.png")));
        using var after = Read(p);
        var t = InTexture(201);
        Assert.Equal(Ink, after.GetPixel(t.Left, t.Top));
        Assert.Equal(Paper, after.GetPixel(t.Right - 1, t.Bottom - 1)); // undrawn: the sheet's white, not the old red
        for (var y = 0; y < after.Height; y++)
            for (var x = 0; x < after.Width; x++)
                if (!t.Contains(x, y)) Assert.Equal(before.GetPixel(x, y), after.GetPixel(x, y));
    }

    [Fact]
    public void AnOpaqueRgbaSheetGetsItsBackgroundNotAHole()
    {
        using var p = OpaqueHero(rgb: false, (_, _) => Paper);
        var doc = Open(p);
        using var before = Read(p);
        var cell = OnCanvas(doc, 201);
        Fill(doc, 0, SKRectI.Create(cell.Left, cell.Top, cell.Width / 2, cell.Height), Ink);
        // A soft edge too: laid on white, it comes out a solid pale magenta.
        Fill(doc, 0, SKRectI.Create(cell.Left + cell.Width / 2, cell.Top, 1, cell.Height), new SKColor(255, 0, 255, 128));

        GameLinkWriteBack.Write(doc, Plan(p, doc), Options());

        Assert.Equal(6, ColourType(Bytes(p, "Assets/Hero.png")));
        using var after = Read(p);
        var t = InTexture(201);
        Assert.Equal(Ink, after.GetPixel(t.Left, t.Top));
        Assert.Equal(Paper, after.GetPixel(t.Right - 1, t.Bottom - 1));
        var soft = after.GetPixel(t.Left + t.Width / 2, t.Top);
        Assert.Equal(255, soft.Alpha);
        Assert.Equal((byte)255, soft.Red);
        Assert.InRange(soft.Green, (byte)125, (byte)129); // half of white's 255
        Assert.Equal((byte)255, soft.Blue);
        for (var y = 0; y < after.Height; y++)
            for (var x = 0; x < after.Width; x++)
            {
                if (t.Contains(x, y)) Assert.Equal(255, after.GetPixel(x, y).Alpha);
                else Assert.Equal(before.GetPixel(x, y), after.GetPixel(x, y));
            }
    }

    [Fact]
    public void ThePreviewSaysTheRedrawIsLaidOnTheBackground()
    {
        using var p = OpaqueHero(rgb: true, (_, _) => Paper);
        var doc = Open(p);
        Fill(doc, 0, OnCanvas(doc, 201), Ink);

        var plan = Plan(p, doc);

        var bg = Assert.Single(plan.Backgrounds);
        Assert.Equal("Assets/Hero.png", bg.Key);
        Assert.Equal("#ffffff", bg.Value.Hex);
        Assert.False(bg.Value.AlphaChannel);
        Assert.Contains(plan.Notes, n => n.Contains("Assets/Hero.png") && n.Contains("#ffffff") && n.Contains("no transparency"));
        // What the dialog pictures is what will be written: opaque, on white.
        var ready = plan.Cells.Single(c => c.Sprite == 201);
        Assert.Equal(ready.Pixels, ready.Drawn);
        Assert.All(Enumerable.Range(0, ready.Pixels!.Length / 4), i => Assert.Equal(255, ready.Pixels[i * 4 + 3]));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ASheetWhoseCornersDisagreeIsRefusedAndSaysWhy(bool rgb)
    {
        // A checkerboard painted into the pixels: no one colour to lay a
        // redraw's empty half on.
        using var p = OpaqueHero(rgb, Checker);
        var doc = Open(p);
        var c201 = OnCanvas(doc, 201);
        Fill(doc, 0, SKRectI.Create(c201.Left, c201.Top, c201.Width / 2, c201.Height), Ink);
        var original = Bytes(p, "Assets/Hero.png");

        var plan = Plan(p, doc);

        Assert.False(plan.CanWrite);
        var cell = plan.Cells.Single(c => c.Sprite == 201);
        Assert.Equal(GameWriteBackStatus.Stale, cell.Status);
        Assert.Contains("edge", cell.Reason);
        Assert.Contains("#ffffff", cell.Reason);
        Assert.Contains("#cccccc", cell.Reason);
        Assert.Contains("transparency", cell.Reason);
        Assert.Empty(plan.Backgrounds);
        Assert.Throws<GameWriteBackException>(() => GameLinkWriteBack.Write(doc, plan, Options()));
        Assert.Equal(original, Bytes(p, "Assets/Hero.png"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AFullyOpaqueRedrawNeedsNoBackgroundSoEvenACheckerSheetTakesIt(bool rgb)
    {
        // Nothing of the redraw is see-through, so nothing is laid on anything:
        // the cell is the same whatever surrounds it, and the write goes ahead.
        using var p = OpaqueHero(rgb, Checker);
        var doc = Open(p);
        using var before = Read(p);
        Fill(doc, 0, OnCanvas(doc, 201), Ink);

        var plan = Plan(p, doc);
        Assert.True(plan.CanWrite, string.Join("; ", plan.Cells.Select(c => $"{c.Name}:{c.Status}:{c.Reason}")));
        GameLinkWriteBack.Write(doc, plan, Options());

        Assert.Equal(rgb ? 2 : 6, ColourType(Bytes(p, "Assets/Hero.png")));
        using var after = Read(p);
        var t = InTexture(201);
        for (var y = 0; y < after.Height; y++)
            for (var x = 0; x < after.Width; x++)
                Assert.Equal(t.Contains(x, y) ? Ink : before.GetPixel(x, y), after.GetPixel(x, y));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ASecondWriteBackIsNotFooledByInkTheFirstLeftOnACorner(bool rgb)
    {
        // Hero_1's cell holds the sheet's bottom-left corner. The first write
        // puts ink there; the corner is a sprite's pixel, not the background,
        // and must not read as a checkerboard the next time.
        using var p = OpaqueHero(rgb, (_, _) => Paper);
        var doc = Open(p);
        var cell = OnCanvas(doc, 201);
        Fill(doc, 0, SKRectI.Create(cell.Left, cell.Top, cell.Width / 2, cell.Height), Ink);
        GameLinkWriteBack.Write(doc, Plan(p, doc), Options());
        using (var first = Read(p)) Assert.Equal(Ink, first.GetPixel(0, 99));

        Fill(doc, 0, SKRectI.Create(cell.Left, cell.Top, 4, 4), new SKColor(0, 200, 0));
        var again = Plan(p, doc);

        Assert.True(again.CanWrite, string.Join("; ", again.Cells.Select(c => $"{c.Name}:{c.Status}:{c.Reason}")));
        Assert.Equal("#ffffff", again.Backgrounds["Assets/Hero.png"].Hex);
    }

    [Fact]
    public void ASheetWithRealTransparencyIsNotGivenABackground()
    {
        // The hero sheet's surround is alpha 40: real transparency, so as before.
        using var p = Hero();
        var doc = Open(p);
        var cell = OnCanvas(doc, 201);
        Fill(doc, 0, SKRectI.Create(cell.Left, cell.Top, cell.Width / 2, cell.Height), Ink);

        var plan = Plan(p, doc);
        GameLinkWriteBack.Write(doc, plan, Options());

        Assert.Empty(plan.Backgrounds);
        Assert.DoesNotContain(plan.Notes, n => n.Contains("transparency"));
        using var after = Read(p);
        Assert.Equal(0, after.GetPixel(InTexture(201).Right - 1, InTexture(201).Bottom - 1).Alpha);
    }

    [Fact]
    public void ABackgroundChangedBetweenThePreviewAndTheWriteStopsIt()
    {
        // The cells are untouched, so their hashes still match; only the
        // surround changed, and the redraw would land on the old colour.
        using var p = OpaqueHero(rgb: true, (_, _) => Paper);
        var doc = Open(p);
        Fill(doc, 0, OnCanvas(doc, 201), Ink);
        var plan = Plan(p, doc);
        p.Write("Assets/Hero.png", OpaqueAtlasPng(rgb: true,
            (x, y) => HeroCells.Any(c => InTexture(c.Id).Contains(x, y)) ? Paper : new SKColor(240, 240, 240)));
        var changed = Bytes(p, "Assets/Hero.png");

        var e = Assert.Throws<GameWriteBackException>(() => GameLinkWriteBack.Write(doc, plan, Options()));

        Assert.Contains("background", e.Message);
        Assert.Equal(changed, Bytes(p, "Assets/Hero.png"));
    }
}
