using System.Diagnostics;
using Lightbox.Core.Cleanup;
using Lightbox.Core.Documents;
using Xunit.Abstractions;

namespace Lightbox.Core.Tests.Cleanup;

/// <summary>
/// The cleaner runs on the thread the artist draws on — a preview, and each
/// generated inbetween when the opt-in is on — so a dense drawing must not
/// freeze it. The perf review measured the first version at 1.5 s (plain) and
/// 6 s (guided) on 300 lines of 100 points, growing with the square of the
/// drawing: every end was tested against every segment. These budgets are
/// loose, as the suite's are, and catch that coming back.
/// </summary>
public class LineCleanerPerformanceTests(ITestOutputHelper output)
{
    /// <summary>A dense key: wobbly lines in rows, crossing a few others.</summary>
    private static List<Stroke> Dense(int lines, int points, int seed)
    {
        var drawing = new List<Stroke>(lines);
        for (var i = 0; i < lines; i++)
        {
            // More lines spread over more paper, at the same density: crowding
            // more lines into one place costs more per end by nature, and
            // the doubling tests are about the shape of the cost, not crowding.
            var x0 = 20.0 + (i * 37 % Math.Max(1700, 6 * lines));
            var y0 = 20.0 + (i * 53 % 1000);
            drawing.Add(new Stroke
            {
                Brush = new BrushSettings { Size = 3 },
                Points = [.. Enumerable.Range(0, points).Select(k =>
                    new StrokePoint(x0 + k * 1.5, y0 + 2 * Math.Sin((k + seed + i) / 3.0), 0.7))],
            });
        }
        return drawing;
    }

    private static double Fastest(Action run, int tries = 3)
    {
        run();
        var best = double.MaxValue;
        for (var i = 0; i < tries; i++)
        {
            var start = Stopwatch.GetTimestamp();
            run();
            best = Math.Min(best, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        }
        return best;
    }

    [Fact]
    [Trait("Category", "Performance")]
    public void CleaningADenseDrawingStaysWithinItsBudget()
    {
        var drawing = Dense(300, 100, 0);
        var keys = new IReadOnlyList<Stroke>[] { Dense(300, 100, 7), Dense(300, 100, 13) };

        var plain = Fastest(() => LineCleaner.Clean(drawing, CleanupStrength.Medium));
        var guided = Fastest(() => LineCleaner.CleanGuided(drawing, keys));
        var measure = Fastest(() => LineCleaner.Measure(keys));
        output.WriteLine($"300 lines x 100 points: plain {plain:F0} ms, guided {guided:F0} ms, measuring the keys {measure:F0} ms");

        // Loose, as the suite's budgets are, and in a Debug build: the quadratic
        // version this guards against took 1.5 s plain and 6 s guided in Release.
        // Release budgets — CI runs Release — under the 1.5 s and 6 s the
        // quadratic version took there; a Debug run gets four times as long.
        // The doubling tests below catch the shape on any machine.
        Assert.True(plain < 1400 * BuildFactor, $"plain clean took {plain:F0} ms");
        Assert.True(guided < 5000 * BuildFactor, $"guided clean took {guided:F0} ms");
    }

#if DEBUG
    private const double BuildFactor = 4;
#else
    private const double BuildFactor = 1;
#endif

    /// <summary>
    /// Guided, quadrupled for the same reason as the plain test below: twice the
    /// lines measured 1.8–2.1× against a limit of 3×, too close to the
    /// quadratic version's 4× to be trusted. Quadrupled, measured 2026-11-30 in
    /// Release: correct 3.3–4.3× alone and under six-way load, quadratic 16.4×.
    /// </summary>
    [Fact]
    [Trait("Category", "Performance")]
    public void FourTimesTheLinesCleansTowardKeysInAboutFourTimesTheTime()
    {
        var (small, smallKeys) = (Dense(300, 100, 0), new IReadOnlyList<Stroke>[] { Dense(300, 100, 7), Dense(300, 100, 13) });
        var (large, largeKeys) = (Dense(1200, 100, 0), new IReadOnlyList<Stroke>[] { Dense(1200, 100, 7), Dense(1200, 100, 13) });

        var (a, b) = FastestOfEach(() => LineCleaner.CleanGuided(small, smallKeys), () => LineCleaner.CleanGuided(large, largeKeys));
        output.WriteLine($"guided: 300 lines {a:F0} ms, 1200 lines {b:F0} ms, ratio {b / a:F2}");

        Assert.True(b < 8 * a + 50, $"1200 lines cost {b / a:F2}x what 300 did");
    }

    /// <summary>
    /// The fastest of several alternating runs of each — both warmed first, so
    /// neither is timed on code the JIT has not finished with, and interleaved,
    /// so a burst of load on the runner lands on both rather than on one.
    /// </summary>
    private static (double Small, double Large) FastestOfEach(Action small, Action large, int tries = 5)
    {
        small();
        large();
        var (a, b) = (double.MaxValue, double.MaxValue);
        for (var i = 0; i < tries; i++)
        {
            var start = Stopwatch.GetTimestamp();
            small();
            a = Math.Min(a, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            start = Stopwatch.GetTimestamp();
            large();
            b = Math.Min(b, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        }
        return (a, b);
    }

    /// <summary>
    /// Four times the lines, not two: doubling could not tell the two apart. The
    /// correct cleaner measured 2.1–2.45× for twice the lines locally and 3.37×
    /// on a loaded CI runner; the quadratic one — the grid switched off, every
    /// end tested against every segment — measured 3.95×. A limit between those
    /// either flakes or misses. Quadrupled, measured 2026-11-30 in Release: the
    /// correct cleaner 4.2–4.8× alone and up to 5.8× with six copies running at
    /// once; the quadratic one 14.9×. The limit of 8 sits about halfway between
    /// them in ratio terms, with room on both sides. A Debug build measured
    /// 5.0–5.4×, under four-way load included.
    /// </summary>
    [Fact]
    [Trait("Category", "Performance")]
    public void FourTimesTheLinesCostsAboutFourTimesNotSixteen()
    {
        var small = Dense(300, 100, 0);
        var large = Dense(1200, 100, 0);

        var (a, b) = FastestOfEach(() => LineCleaner.Clean(small), () => LineCleaner.Clean(large));
        output.WriteLine($"300 lines {a:F0} ms, 1200 lines {b:F0} ms, ratio {b / a:F2}");

        Assert.True(b < 8 * a + 50, $"1200 lines cost {b / a:F2}x what 300 did");
    }
}
