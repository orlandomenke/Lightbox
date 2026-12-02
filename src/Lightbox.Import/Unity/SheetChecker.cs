namespace Lightbox.Import.Unity;

/// <summary>An opaque colour, as a PNG row stores it.</summary>
public readonly record struct Rgb(byte R, byte G, byte B)
{
    /// <summary>The colour as <c>#rrggbb</c>.</summary>
    public string Hex => $"#{R:x2}{G:x2}{B:x2}";
}

/// <summary>The two colours of a checkerboard painted into a sheet.</summary>
/// <param name="Light">The brighter square.</param>
/// <param name="Dark">The darker square.</param>
public sealed record SheetCheckerColours(Rgb Light, Rgb Dark)
{
    /// <summary>
    /// True when a colour lies on the line between the two squares, or within
    /// <see cref="SheetChecker.Tolerance"/> of it: either square, a noisy one,
    /// or the blend where two meet. A colour off that line (ink, an outline, a
    /// pale skin tone beside a grey checker) is not checker, however light.
    /// </summary>
    /// <remarks>
    /// The line runs a little past each square (<see cref="SheetChecker.Overshoot"/>
    /// of the gap between them): a JPEG-derived checker rings at every square's
    /// edge, a few units lighter than the light square and darker than the dark
    /// one. On one real sheet that ringing was 4% of the background, left as
    /// specks when the line stopped at the squares.
    /// </remarks>
    public bool Matches(byte r, byte g, byte b)
    {
        double dr = Dark.R - Light.R, dg = Dark.G - Light.G, db = Dark.B - Light.B;
        double pr = r - Light.R, pg = g - Light.G, pb = b - Light.B;
        var len = dr * dr + dg * dg + db * db;
        var t = len == 0 ? 0 : Math.Clamp((pr * dr + pg * dg + pb * db) / len, -SheetChecker.Overshoot, 1 + SheetChecker.Overshoot);
        double er = pr - t * dr, eg = pg - t * dg, eb = pb - t * db;
        return er * er + eg * eg + eb * eb <= SheetChecker.Tolerance * SheetChecker.Tolerance;
    }
}

/// <summary>
/// Recognising a checkerboard painted into a game sheet's pixels: the pattern an
/// image editor shows for "transparent", saved as colour (Q314).
/// </summary>
/// <remarks>
/// <para>
/// <b>Learnt from the sheet's edge</b>, where a sheet's background shows most
/// reliably: the two commonest colours there must cover most of it, each a fair
/// share, and the pattern must <b>alternate</b> along it. The last is what tells
/// a checker from a sheet split into two flat colours, sky over ground, whose
/// lower half is art.
/// </para>
/// <para>
/// <b>No square size is fitted.</b> A pixel counts as checker by its colour
/// alone (<see cref="SheetCheckerColours.Matches"/>), and a cleanup keys out only
/// checker pixels joined to the sheet's edge. A fitted pattern would have to
/// survive JPEG ringing and seams a pixel wide; the colour line takes both.
/// </para>
/// </remarks>
public static class SheetChecker
{
    /// <summary>How far, in RGB, a pixel may lie from the line between the two squares.</summary>
    public const int Tolerance = 12;

    /// <summary>How far past each square the colour line runs, as a share of the gap between them.</summary>
    public const double Overshoot = 0.35;

    /// <summary>Colours within this per channel are one cluster when the edge is counted.</summary>
    private const int Cluster = 8;

    /// <summary>More distinct colours than this on the edge is art, not a pattern.</summary>
    private const int MaxClusters = 256;

    /// <summary>
    /// The checkerboard on a sheet's edge, or null when the edge is not one.
    /// </summary>
    /// <param name="edges">Runs of edge pixels in order, typically the top and bottom rows and the left and right columns.</param>
    public static SheetCheckerColours? Recognise(IReadOnlyList<Rgb[]> edges)
    {
        var total = edges.Sum(e => e.Length);
        if (total < 8) return null;

        var clusters = new List<(Rgb Seed, long R, long G, long B, int N)>();
        foreach (var edge in edges)
            foreach (var c in edge)
            {
                var i = clusters.FindIndex(k => Near(k.Seed, c, Cluster));
                if (i < 0)
                {
                    if (clusters.Count == MaxClusters) return null;
                    clusters.Add((c, c.R, c.G, c.B, 1));
                }
                else
                {
                    var k = clusters[i];
                    clusters[i] = (k.Seed, k.R + c.R, k.G + c.G, k.B + c.B, k.N + 1);
                }
            }
        if (clusters.Count < 2) return null;
        var top = clusters.OrderByDescending(k => k.N).Take(2)
            .Select(k => (Colour: new Rgb((byte)(k.R / k.N), (byte)(k.G / k.N), (byte)(k.B / k.N)), k.N)).ToList();
        if (top[0].N + top[1].N < total * 0.75 || top[1].N < total * 0.15) return null;
        if (Near(top[0].Colour, top[1].Colour, 2 * Cluster)) return null;

        var (a, b) = (top[0].Colour, top[1].Colour);
        var colours = Brightness(a) >= Brightness(b) ? new SheetCheckerColours(a, b) : new SheetCheckerColours(b, a);
        if (edges.Sum(e => e.Count(c => colours.Matches(c.R, c.G, c.B))) < total * 0.85) return null;

        // It must alternate: a checker changes square again and again along its
        // edge; two flat areas change once.
        var changes = 0;
        var edgesThatChange = 0;
        foreach (var edge in edges)
        {
            var n = 0;
            int? last = null;
            foreach (var c in edge)
            {
                int? side = Near(c, a, Cluster) ? 0 : Near(c, b, Cluster) ? 1 : null;
                if (side is null) continue;
                if (last is not null && side != last) n++;
                last = side;
            }
            changes += n;
            if (n >= 2) edgesThatChange++;
        }
        return changes >= 6 && edgesThatChange >= 2 ? colours : null;
    }

    private static int Brightness(Rgb c) => c.R + c.G + c.B;

    private static bool Near(Rgb a, Rgb b, int tolerance) =>
        Math.Abs(a.R - b.R) <= tolerance && Math.Abs(a.G - b.G) <= tolerance && Math.Abs(a.B - b.B) <= tolerance;
}
