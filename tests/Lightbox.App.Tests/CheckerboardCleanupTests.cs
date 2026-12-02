using Lightbox.App.Services;
using Lightbox.Import.Unity;
using SkiaSharp;
using static Lightbox.App.Tests.GameLinkWriteBackTests;
using static Lightbox.Raster.Tests.UnityFixture;

namespace Lightbox.App.Tests;

/// <summary>
/// Making a game sheet with a painted checkerboard really transparent (Q314):
/// its own step, offered from write-back's refusal, and the first time the link
/// changes pixels outside the cells being drawn. Hence its own proof: every
/// pixel is either unchanged, or was checker, connected to the sheet's edge,
/// and is now fully transparent.
/// </summary>
public class CheckerboardCleanupTests : IDisposable
{
    private readonly string _backups = Path.Combine(Path.GetTempPath(), "lightbox-cc-" + System.Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_backups, recursive: true); } catch (DirectoryNotFoundException) { }
    }

    private GameWriteBackOptions Options() => new() { BackupDirectory = _backups };

    internal static readonly SKColor Light = new(255, 255, 255), Dark = new(204, 204, 204);

    internal static SKColor Checker(int x, int y) => ((x / 8) + (y / 8)) % 2 == 0 ? Light : Dark;

    /// <summary>
    /// The hero sheet on a painted checker, each figure with a white highlight
    /// inside it: white, but enclosed by the figure, so not background.
    /// </summary>
    internal static Project CheckerHero(bool rgb)
    {
        var p = OpaqueHero(rgb, Checker);
        using var bmp = Read(p);
        foreach (var c in HeroCells)
        {
            var t = InTexture(c.Id);
            for (var y = t.MidY - 1; y <= t.MidY; y++)
                for (var x = t.MidX - 1; x <= t.MidX; x++)
                    bmp.SetPixel(x, y, Light);
        }
        using var img = SKImage.FromBitmap(bmp);
        using var enc = img.Encode(SKEncodedImageFormat.Png, 100);
        var bytes = enc.ToArray();
        // Re-encoding through Skia from an unpremultiplied bitmap would add alpha
        // to an RGB fixture; keep the kind the test asked for.
        if (rgb)
        {
            using var opaque = new SKBitmap(new SKImageInfo(bmp.Width, bmp.Height, SKColorType.Rgba8888, SKAlphaType.Opaque));
            for (var y = 0; y < bmp.Height; y++)
                for (var x = 0; x < bmp.Width; x++)
                    opaque.SetPixel(x, y, bmp.GetPixel(x, y));
            using var oi = SKImage.FromBitmap(opaque);
            bytes = oi.Encode(SKEncodedImageFormat.Png, 100).ToArray();
        }
        Assert.Equal(rgb ? 2 : 6, ColourType(bytes));
        p.Write("Assets/Hero.png", bytes);
        return p;
    }

    private CheckerboardCleanup PlanCleanup(Project p, Lightbox.Core.Documents.Doc doc) =>
        GameLinkWriteBack.PlanCleanup(doc, UnityProjectScanner.Scan(p.Root), "Assets/Hero.png", Options());

    /// <summary>True for a pixel inside a figure (the inset fill), where nothing may change.</summary>
    private static bool InFigure(int x, int y) => HeroCells.Any(c =>
    {
        var t = InTexture(c.Id);
        return x >= t.Left + 3 && x < t.Right - 3 && y >= t.Top + 3 && y < t.Bottom - 3;
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ACheckerboardSheetComesOutTransparentAndNothingElseChanges(bool rgb)
    {
        using var p = CheckerHero(rgb);
        var doc = Open(p);
        using var before = Read(p);

        var plan = PlanCleanup(p, doc);
        Assert.Null(plan.Refused);
        Assert.Equal("#ffffff", plan.Colours!.Light.Hex);
        Assert.Equal("#cccccc", plan.Colours.Dark.Hex);
        var result = GameLinkWriteBack.Clean(doc, plan, Options());

        Assert.Equal(6, ColourType(Bytes(p, "Assets/Hero.png")));   // it has an alpha channel now
        Assert.True(File.Exists(result.Backup));
        Assert.StartsWith(_backups, result.Backup);
        using var after = Read(p);
        long keyed = 0;
        for (var y = 0; y < after.Height; y++)
            for (var x = 0; x < after.Width; x++)
            {
                var a = after.GetPixel(x, y);
                if (InFigure(x, y)) Assert.Equal(before.GetPixel(x, y), a);   // the figure, its white highlight included
                else
                {
                    Assert.Equal(new SKColor(0, 0, 0, 0), a);   // stored as zero, as write-back stores a clear pixel
                    keyed++;
                }
            }
        Assert.Equal(keyed, result.Keyed);
        Assert.Equal(plan.Keyed, result.Keyed);
    }

    [Fact]
    public void AfterTheCleanupTheWriteBackGoesAheadWithoutReopeningTheClip()
    {
        // The cells' pixels changed, so the clip's record follows them, as it
        // does after a write-back; the redraw then lands on real transparency.
        using var p = CheckerHero(rgb: true);
        var doc = Open(p);
        var cell = OnCanvas(doc, 201);
        Fill(doc, 0, SKRectI.Create(cell.Left, cell.Top, cell.Width / 2, cell.Height), Ink);
        var refused = GameLinkWriteBack.Plan(doc, UnityProjectScanner.Scan(p.Root), Options());
        Assert.False(refused.CanWrite);
        Assert.Equal(["Assets/Hero.png"], refused.MixedBackground);

        GameLinkWriteBack.Clean(doc, PlanCleanup(p, doc), Options());
        var plan = GameLinkWriteBack.Plan(doc, UnityProjectScanner.Scan(p.Root), Options());

        Assert.True(plan.CanWrite, string.Join("; ", plan.Cells.Select(c => $"{c.Name}:{c.Status}:{c.Reason}")));
        Assert.Empty(plan.Backgrounds);
        Assert.Empty(plan.MixedBackground);
        GameLinkWriteBack.Write(doc, plan, Options());
        using var after = Read(p);
        var t = InTexture(201);
        Assert.Equal(Ink, after.GetPixel(t.Left, t.Top));
        Assert.Equal(0, after.GetPixel(t.Right - 1, t.Bottom - 1).Alpha);
    }

    [Fact]
    public void AFlatBackgroundIsNotListedForCleanup()
    {
        using var p = OpaqueHero(rgb: true, (_, _) => Paper);
        var doc = Open(p);
        Fill(doc, 0, OnCanvas(doc, 201), Ink);

        Assert.Empty(GameLinkWriteBack.Plan(doc, UnityProjectScanner.Scan(p.Root), Options()).MixedBackground);
        var plan = PlanCleanup(p, doc);
        Assert.NotNull(plan.Refused);   // nothing to clean: it has one background colour
    }

    [Fact]
    public void AnEdgeThatIsNotACheckerIsRefusedAndNothingIsWritten()
    {
        // Two flat colours, sky over ground: no one background, and no checker either.
        using var p = OpaqueHero(rgb: true, (_, y) => y < 50 ? new SKColor(120, 170, 230) : new SKColor(90, 60, 30));
        var doc = Open(p);
        var original = Bytes(p, "Assets/Hero.png");

        var plan = PlanCleanup(p, doc);

        Assert.Contains("checker", plan.Refused);
        Assert.Throws<GameWriteBackException>(() => GameLinkWriteBack.Clean(doc, plan, Options()));
        Assert.Equal(original, Bytes(p, "Assets/Hero.png"));
    }

    [Fact]
    public void ASheetChangedSinceThePreviewIsNotCleaned()
    {
        using var p = CheckerHero(rgb: true);
        var doc = Open(p);
        var plan = PlanCleanup(p, doc);
        p.Write("Assets/Hero.png", OpaqueAtlasPng(rgb: true, (x, y) => ((x / 8) + (y / 8)) % 2 == 0 ? Light : new SKColor(200, 200, 200)));
        var changed = Bytes(p, "Assets/Hero.png");

        var e = Assert.Throws<GameWriteBackException>(() => GameLinkWriteBack.Clean(doc, plan, Options()));

        Assert.Contains("changed", e.Message);
        Assert.Equal(changed, Bytes(p, "Assets/Hero.png"));
    }

    [Fact]
    public void TheProofCatchesAFigurePixelKeyedOutAndNothingIsWritten()
    {
        // The seam keys one pixel of a figure as well: the proof, which checks
        // every changed pixel was checker, must refuse it.
        using var p = CheckerHero(rgb: false);
        var doc = Open(p);
        var original = Bytes(p, "Assets/Hero.png");
        var t = InTexture(201);
        var plan = PlanCleanup(p, doc);

        var e = Assert.Throws<GameWriteBackException>(() => GameLinkWriteBack.Clean(doc, plan,
            Options() with { KeyAlso = (x, y) => x == t.Left + 5 && y == t.Top + 5 }));

        Assert.Contains($"({t.Left + 5}, {t.Top + 5})", e.Message);
        Assert.Equal(original, Bytes(p, "Assets/Hero.png"));
        Assert.DoesNotContain(Directory.GetFiles(Path.Combine(p.Root, "Assets")), f => Path.GetFileName(f).StartsWith('.'));   // no staging file left
    }

    [Fact]
    public void TheProofCatchesAnEnclosedHighlightKeyedOutAndNothingIsWritten()
    {
        // White, so checker-coloured, but enclosed by the figure: the proof works
        // out joining the edge again from the files, not from the plan's mask.
        using var p = CheckerHero(rgb: true);
        var doc = Open(p);
        var original = Bytes(p, "Assets/Hero.png");
        var t = InTexture(201);
        var plan = PlanCleanup(p, doc);
        Assert.False(plan.KeyedAt(t.MidX, t.MidY));   // the planning flood left it

        var e = Assert.Throws<GameWriteBackException>(() => GameLinkWriteBack.Clean(doc, plan,
            Options() with { KeyAlso = (x, y) => x == t.MidX && y == t.MidY }));

        Assert.Contains("not joined to the sheet's edge", e.Message);
        Assert.Equal(original, Bytes(p, "Assets/Hero.png"));
    }

    [Fact]
    public void TheMetaAndClipAreNeverTouched()
    {
        using var p = CheckerHero(rgb: true);
        var doc = Open(p);
        var meta = Bytes(p, "Assets/Hero.png.meta");
        var anim = Bytes(p, "Assets/Hero/Run.anim");

        GameLinkWriteBack.Clean(doc, PlanCleanup(p, doc), Options());

        Assert.Equal(meta, Bytes(p, "Assets/Hero.png.meta"));
        Assert.Equal(anim, Bytes(p, "Assets/Hero/Run.anim"));
    }
}
