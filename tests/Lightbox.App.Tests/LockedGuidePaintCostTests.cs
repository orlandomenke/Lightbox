using System.Diagnostics;
using Lightbox.App.Rendering;
using SkiaSharp;

namespace Lightbox.App.Tests;

/// <summary>
/// A locked rig paints at about the cost of an unlocked one (Q324).
/// </summary>
/// <remarks>
/// <para>
/// The locked look is a dash, and a dashed Skia stroke is generated dash by
/// dash. Guide lines are drawn far past the page — a ray reaches
/// <c>(W + H) × 2</c> so it crosses any view — and a grid steps across twice
/// the larger side, so dashing them as drawn cost 5–7× an unlocked paint
/// (perf-warden, 2026-12-18: 2.8 ms against 0.54 at twelve guides, 28.7 against
/// 4.2 at a hundred — over a 60 Hz frame). Two changes bring it back: a dashed
/// segment is cut to what the canvas can show before it is drawn, and a locked
/// grid — the one guide whose lines fill the view — stays solid at the locked alpha.
/// </para>
/// <para>
/// <b>The threshold was set by breaking it.</b> On this rig, three runs each:
/// the dash as first written 1.55, 1.57, 1.62; clipped alone 1.25, 1.30, 1.51;
/// clipped with solid grids 0.88, 0.97, 1.12. 1.35 passes only the last.
/// </para>
/// <para>
/// A ratio of minima, never an absolute (timing-tests-take-the-minimum): the
/// same rig, the same surface, locked against at rest. 960×540, because a
/// render in this suite stays off the runner's 4K limit.
/// </para>
/// </remarks>
public class LockedGuidePaintCostTests(ITestOutputHelper output)
{
    private const int W = 960, H = 540;

    /// <summary>Twelve guides, a third each grids, isometric rigs and vanishing points.</summary>
    private static List<GuidePainter.Line> Rig(GuidePainter.Emphasis emphasis)
    {
        var rig = new List<GuidePainter.Line>();
        for (var i = 0; i < 4; i++)
        {
            rig.Add(new GuidePainter.Line(1, 40 + i * 30, 30 + i * 20, 64 + i * 8, [0.0], Emphasis: emphasis));
            rig.Add(new GuidePainter.Line(2, 300 + i * 40, 200 + i * 25, 32, [30.0, 150.0, 90.0], Emphasis: emphasis));
            rig.Add(new GuidePainter.Line(3, 100 + i * 200, 120 + i * 30, 0, [0.0, 30.0, 60.0, 90.0, 120.0, 150.0], Emphasis: emphasis));
        }
        return rig;
    }

    private static double MinMs(SKCanvas canvas, List<GuidePainter.Line> rig)
    {
        var best = double.MaxValue;
        for (var batch = 0; batch < 7; batch++)
        {
            var clock = Stopwatch.StartNew();
            for (var i = 0; i < 10; i++) GuidePainter.Paint(canvas, rig, null, W, H, 1f);
            best = Math.Min(best, clock.Elapsed.TotalMilliseconds / 10);
        }
        return best;
    }

    [Fact]
    [Trait("Category", "Performance")]
    public void ALockedRigPaintsAtAboutTheCostOfOneAtRest()
    {
        using var bmp = new SKBitmap(new SKImageInfo(W, H, SKColorType.Rgba8888, SKAlphaType.Premul));
        using var canvas = new SKCanvas(bmp);
        var rest = Rig(GuidePainter.Emphasis.None);
        var locked = Rig(GuidePainter.Emphasis.Locked);
        MinMs(canvas, rest); // warm both paths
        MinMs(canvas, locked);

        var restMs = MinMs(canvas, rest);
        var lockedMs = MinMs(canvas, locked);
        var ratio = lockedMs / restMs;
        output.WriteLine($"at rest {restMs:F3} ms, locked {lockedMs:F3} ms, ratio {ratio:F2}");
        Assert.True(ratio < 1.35, $"a locked rig paints {ratio:F1}× a rig at rest ({lockedMs:F2} against {restMs:F2} ms)");
    }

    /// <summary>The clip must not lose the dashes that are on screen.</summary>
    [Fact]
    public void ALockedLineIsStillDashedAcrossTheWholeCanvas()
    {
        using var bmp = new SKBitmap(new SKImageInfo(W, H, SKColorType.Rgba8888, SKAlphaType.Premul));
        using var canvas = new SKCanvas(bmp);
        canvas.Clear(SKColors.Transparent);
        GuidePainter.Paint(canvas, [new GuidePainter.Line(0, 0, 270, 0, [0.0], Emphasis: GuidePainter.Emphasis.Locked)], null, W, H, 1f);
        canvas.Flush();

        int lit = 0, gaps = 0, firstLit = -1, lastLit = -1;
        for (var x = 0; x < W; x++)
        {
            if (bmp.GetPixel(x, 270).Alpha > 0)
            {
                lit++;
                if (firstLit < 0) firstLit = x;
                lastLit = x;
            }
            else if (firstLit >= 0) gaps++;
        }
        output.WriteLine($"lit {lit}, first {firstLit}, last {lastLit}");
        Assert.True(firstLit <= 10 && lastLit >= W - 11, $"the dashes run {firstLit}..{lastLit}, not edge to edge");
        Assert.InRange(lit, W * 0.45, W * 0.75); // 6 on, 4 off
    }
}
