using Lightbox.Import.Unity;

namespace Lightbox.Raster.Tests;

/// <summary>
/// Recognising a checkerboard painted into a game sheet's pixels, the
/// "transparent" pattern an image editor shows, saved as colour (Q314). It is
/// learnt from the sheet's edge, and a pixel is checker when its colour lies on
/// the line between the pattern's two colours, so the blended pixels where two
/// squares meet are checker too.
/// </summary>
public class SheetCheckerTests
{
    private static readonly Rgb White = new(255, 255, 255), Grey = new(204, 204, 204);

    /// <summary>An edge run of squares of <paramref name="size"/> px, starting with <paramref name="first"/>.</summary>
    private static Rgb[] Run(int length, int size, Rgb first, Rgb second) =>
        [.. Enumerable.Range(0, length).Select(i => (i / size) % 2 == 0 ? first : second)];

    private static Rgb[][] CheckerEdges(int w, int h, int size, Rgb a, Rgb b) =>
    [
        Run(w, size, a, b), Run(w, size, (h - 1) / size % 2 == 0 ? a : b, (h - 1) / size % 2 == 0 ? b : a),
        Run(h, size, a, b), Run(h, size, (w - 1) / size % 2 == 0 ? a : b, (w - 1) / size % 2 == 0 ? b : a),
    ];

    [Fact]
    public void ATwoColourCheckerOnTheEdgeIsRecognisedWithItsColours()
    {
        var found = SheetChecker.Recognise(CheckerEdges(160, 100, 8, White, Grey));

        Assert.NotNull(found);
        Assert.Equal(new HashSet<Rgb> { White, Grey }, new HashSet<Rgb> { found.Light, found.Dark });
        Assert.Equal(White, found.Light);
    }

    [Fact]
    public void ANoisyCheckerWithBlendedSeamsIsStillRecognised()
    {
        // As on a JPEG-derived sheet: a few units of noise, and a blended pixel
        // where two squares meet.
        var rng = new Random(3);
        Rgb Noisy(Rgb c) { var d = rng.Next(-3, 4); return new((byte)Math.Clamp(c.R + d, 0, 255), (byte)Math.Clamp(c.G + d, 0, 255), (byte)Math.Clamp(c.B + d, 0, 255)); }
        var edges = CheckerEdges(630, 500, 10, new Rgb(214, 214, 214), new Rgb(172, 172, 172))
            .Select(e => e.Select((c, i) => i % 10 == 0 ? new Rgb(193, 193, 193) : Noisy(c)).ToArray()).ToArray();

        var found = SheetChecker.Recognise(edges);

        Assert.NotNull(found);
        Assert.InRange(found.Light.R, 211, 217);
        Assert.InRange(found.Dark.R, 169, 175);
    }

    [Fact]
    public void AFlatEdgeIsNotAChecker()
    {
        Rgb[] flat = [.. Enumerable.Repeat(White, 200)];
        Assert.Null(SheetChecker.Recognise([flat, flat, flat, flat]));
    }

    [Fact]
    public void AnEdgeSplitIntoTwoFlatColoursIsNotAChecker()
    {
        // Sky above, ground below: two colours, but nothing alternates. Keying
        // both out would take the ground's art with them.
        Rgb sky = new(120, 170, 230), ground = new(90, 60, 30);
        Rgb[] side = [.. Enumerable.Range(0, 100).Select(i => i < 70 ? sky : ground)];
        Assert.Null(SheetChecker.Recognise([[.. Enumerable.Repeat(sky, 160)], [.. Enumerable.Repeat(ground, 160)], side, side]));
    }

    [Fact]
    public void AnEdgeMostlyCoveredByArtIsNotAChecker()
    {
        var rng = new Random(5);
        Rgb[] art = [.. Enumerable.Range(0, 300).Select(_ => new Rgb((byte)rng.Next(256), (byte)rng.Next(256), (byte)rng.Next(256)))];
        Assert.Null(SheetChecker.Recognise([art, art, art, art]));
    }

    [Theory]
    [InlineData(255, 255, 255, true)]   // the light square
    [InlineData(204, 204, 204, true)]   // the dark square
    [InlineData(230, 230, 230, true)]   // the blend where two squares meet
    [InlineData(199, 199, 199, true)]   // a seam just past the dark colour
    [InlineData(190, 190, 190, true)]   // JPEG ringing, darker than the dark square
    [InlineData(170, 170, 170, false)]  // further past it than ringing goes: a grey in the art
    [InlineData(255, 0, 255, false)]    // ink
    [InlineData(20, 20, 20, false)]     // an outline
    [InlineData(150, 150, 150, false)]  // a grey well below the pattern
    [InlineData(255, 235, 235, false)]  // a pale skin tone: near white, but not on the grey line
    public void APixelIsCheckerWhenItLiesOnTheLineBetweenTheTwoColours(byte r, byte g, byte b, bool expected)
    {
        var checker = new SheetCheckerColours(White, Grey);
        Assert.Equal(expected, checker.Matches(r, g, b));
    }
}
