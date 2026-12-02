using Lightbox.Core.Timeline;
using Xunit;

namespace Lightbox.Core.Tests;

/// <summary>
/// Cutting a game's sprite sheet into sprites, and the slicer checking its own
/// answer (Q309).
///
/// Every sheet here is made up and drawn as text: <c>#</c> is solid ink,
/// <c>+</c> a faint halo (alpha 12, just above the noise floor), <c>.</c>
/// transparent. A real sheet is never copied in — the real ones are checked
/// by the Unity link's end-to-end run, which reads them from the owner's disk.
/// </summary>
public class GameSheetSlicerTests
{
    private static (byte[] Rgba, int W, int H) Sheet(params string[] rows)
    {
        var (w, h) = (rows[0].Length, rows.Length);
        var rgba = new byte[w * h * 4];
        for (var y = 0; y < h; y++)
        {
            Assert.Equal(w, rows[y].Length);
            for (var x = 0; x < w; x++)
            {
                var a = rows[y][x] switch { '#' => (byte)255, '+' => (byte)12, _ => (byte)0 };
                var p = (y * w + x) * 4;
                (rgba[p], rgba[p + 1], rgba[p + 2], rgba[p + 3]) = ((byte)200, (byte)120, (byte)40, a);
            }
        }
        return (rgba, w, h);
    }

    private static GameSheetSlicing Slice(params string[] rows)
    {
        var (rgba, w, h) = Sheet(rows);
        return GameSheetSlicer.Slice(rgba, w, h);
    }

    private static string Rects(GameSheetSlicing s) =>
        string.Join(" ", s.Cells.Select(c => $"{c.Rect.X},{c.Rect.Y},{c.Rect.Width}x{c.Rect.Height}"));

    [Fact]
    public void AClean_sheet_is_cut_to_its_figures_first_time()
    {
        var s = Slice(
            "..............",
            ".###..###..##.",
            ".###..###..##.",
            ".###...#...##.",
            "..............",
            "..##...###....",
            "..##...###....",
            "..............");

        Assert.True(s.Passed, string.Join("; ", s.Checks.Where(c => !c.Passed).Select(c => c.Detail)));
        Assert.Single(s.Attempts);
        // Trimmed to the ink, reading order, top row first.
        Assert.Equal("1,1,3x3 6,1,3x3 11,1,2x3 2,5,2x2 7,5,3x2", Rects(s));
        Assert.Equal([0, 0, 0, 1, 1], s.Cells.Select(c => c.Row).ToArray());
    }

    [Fact]
    public void A_halo_that_joins_two_figures_raises_the_noise_floor_until_they_part()
    {
        // The real fighter atlas's fault, drawn small: a faint halo, above the
        // usual floor, runs from one figure to the next. At the usual floor the
        // two are one blob and one rect holds both; the slicer has to see that
        // and try again higher.
        var s = Slice(
            "............",
            ".###....###.",
            ".###++++###.",
            ".###....###.",
            ".###....###.",
            "............");

        Assert.True(s.Passed, string.Join("; ", s.Checks.Where(c => !c.Passed).Select(c => c.Detail)));
        Assert.Equal("1,1,3x4 8,1,3x4", Rects(s));
        Assert.True(s.Attempts.Count >= 2, "it passed first time, so the halo never joined anything");
        Assert.Contains(s.Attempts[0].Failed, c => c.Check == GameSheetCheck.OneFigurePerRect);
        Assert.True(s.Settings.AlphaFloor >= 12, $"settled at floor {s.Settings.AlphaFloor}");
    }

    [Fact]
    public void A_detached_part_goes_with_its_figure()
    {
        // A sword slash or a spark a few pixels off the figure that throws it.
        var s = Slice(
            "................",
            ".####......####.",
            ".####..#...####.",
            ".####..#...####.",
            ".####......####.",
            ".####......####.",
            "................");

        Assert.True(s.Passed, string.Join("; ", s.Checks.Where(c => !c.Passed).Select(c => c.Detail)));
        Assert.Equal(2, s.Cells.Count);
        Assert.Equal("1,1,7x5 11,1,4x5", Rects(s));
        Assert.True(s.Settings.MergeDetached);
    }

    [Fact]
    public void A_jump_keeps_the_row_s_ground_under_its_pivot()
    {
        // Trimmed rects put every figure's feet at its rect's bottom — so a
        // bottom-centre pivot would land the jump on the ground. The pivot is
        // the row's foot baseline instead, below the jumping figure's rect.
        var s = Slice(
            "..............",
            "......##......",
            ".##...##...##.",
            ".##...##...##.",
            ".##........##.",
            ".##........##.",
            "..............");

        Assert.True(s.Passed, string.Join("; ", s.Checks.Where(c => !c.Passed).Select(c => c.Detail)));
        Assert.Equal(3, s.Cells.Count);
        Assert.All(s.Cells, c => Assert.Equal(6, c.Baseline));
        Assert.All(s.Cells, c => Assert.Equal(6.0, c.PivotPixelY, 6));
        Assert.Equal(0.0, s.Cells[0].PivotY, 6);
        Assert.Equal(-2 / 3.0, s.Cells[1].PivotY, 6);   // rect 1..4, ground at 6: two pixels below a 3-high rect
        Assert.All(s.Cells, c => Assert.Equal(0.5, c.PivotX, 6));
    }

    [Fact]
    public void A_punch_does_not_drag_the_pivot_off_the_feet()
    {
        // A lunge widens the rect on the fist's side; a pivot at the rect's
        // middle would slide the body sideways between frames. The pivot goes
        // where the weight is: the middle of the ink in the figure's lowest
        // quarter, its feet.
        var s = Slice(
            "............",
            ".###........",
            ".##########.",
            ".###........",
            ".###........",
            ".###........",
            ".###........",
            ".###........",
            "............");

        var punch = Assert.Single(s.Cells);
        Assert.Equal(10, punch.Rect.Width);
        Assert.Equal(1.5 / 10, punch.PivotX, 6);   // feet span x 1..3: their middle, 0.5 px in from the rect's left plus 1
    }

    [Fact]
    public void A_row_of_effects_with_no_common_ground_is_pivoted_at_their_centres()
    {
        // Q317. Bursts of different sizes, none standing on anything: pinned
        // to a "ground" a growing blast would hop up and down as it played.
        var s = Slice(
            "................",
            ".###......####..",
            ".###......####..",
            "..........####..",
            "......##..####..",
            "......##..####..",
            "..........####..",
            "..........####..",
            "..........####..",
            "................");

        Assert.True(s.Passed, string.Join("; ", s.Checks.Where(c => !c.Passed).Select(c => c.Detail)));
        Assert.All(s.Cells, c => Assert.False(c.Grounded));
        Assert.All(s.Cells, c => Assert.Equal((0.5, 0.5), (c.PivotX, c.PivotY)));
        Assert.Equal([0], s.EffectRows);
    }

    [Fact]
    public void One_figure_dipping_below_its_row_does_not_lift_the_rest_off_the_ground()
    {
        // A slash or a dust puff lower than the feet: the ground is where most
        // of the row stands, not the lowest pixel in it.
        var s = Slice(
            "..................",
            ".##..##..##...##..",
            ".##..##..##...##..",
            ".##..##..##...##..",
            "..............##..",
            "..............##..",
            "..................");

        Assert.True(s.Passed, string.Join("; ", s.Checks.Where(c => !c.Passed).Select(c => c.Detail)));
        Assert.All(s.Cells, c => Assert.True(c.Grounded));
        Assert.All(s.Cells, c => Assert.Equal(4, c.Baseline));
        Assert.Equal(0, s.Cells[0].PivotY);
        Assert.Equal(2 / 5.0, s.Cells[3].PivotY, 9);   // its rect reaches 2 px below the ground
    }

    [Fact]
    public void A_ground_set_by_an_outlier_fails_the_baseline_check()
    {
        var (rgba, w, h) = Sheet(
            "..............",
            ".##..##..##...",
            ".##..##..##...",
            ".##..##..##...",
            ".........##...",
            ".........##...",
            ".........##...",
            "..............");
        // The lowest pixel is the third figure's, at 7; two of three stand at 4.
        var checks = GameSheetSlicer.Check(rgba, w, h,
        [
            new GameSheetCell(new Box(1, 1, 2, 3), 0, 7),
            new GameSheetCell(new Box(5, 1, 2, 3), 0, 7),
            new GameSheetCell(new Box(9, 1, 2, 6), 0, 7),
        ]);

        Assert.False(Assert.Single(checks, c => c.Check == GameSheetCheck.SharedBaseline).Passed);
    }

    [Fact]
    public void Overlapping_rects_fail_the_check_and_say_how_many()
    {
        var (rgba, w, h) = Sheet(
            "........",
            ".####...",
            ".####...",
            "...####.",
            "...####.",
            "........");
        var cells = new List<GameSheetCell>
        {
            new(new Box(1, 1, 4, 2), 0, 5),
            new(new Box(3, 1, 4, 4), 0, 5),
        };

        var checks = GameSheetSlicer.Check(rgba, w, h, cells);

        var overlap = Assert.Single(checks, c => c.Check == GameSheetCheck.NoOverlap);
        Assert.False(overlap.Passed);
        Assert.Contains("1", overlap.Detail);
    }

    [Fact]
    public void Two_figures_stacked_in_one_rect_fail_one_figure_per_rect()
    {
        // The real atlas's effects rows: an explosion ring joined to a spark
        // from the row below made one tall rect with two drawings in it.
        var (rgba, w, h) = Sheet(
            ".....",
            ".###.",
            ".###.",
            ".###.",
            ".....",
            ".###.",
            ".###.",
            ".....");
        var checks = GameSheetSlicer.Check(rgba, w, h, [new GameSheetCell(new Box(1, 1, 3, 6), 0, 7)]);

        Assert.False(Assert.Single(checks, c => c.Check == GameSheetCheck.OneFigurePerRect).Passed);
    }

    [Fact]
    public void Ink_left_out_of_every_rect_fails_coverage_above_two_percent()
    {
        var (rgba, w, h) = Sheet(
            "..........",
            ".###..###.",
            ".###..###.",
            "..........");
        var checks = GameSheetSlicer.Check(rgba, w, h, [new GameSheetCell(new Box(1, 1, 3, 2), 0, 3)]);

        var coverage = Assert.Single(checks, c => c.Check == GameSheetCheck.Coverage);
        Assert.False(coverage.Passed);
        Assert.Contains("50%", coverage.Detail);
    }

    [Fact]
    public void A_rect_wider_than_its_ink_fails_trimmed()
    {
        var (rgba, w, h) = Sheet(
            "......",
            ".##...",
            ".##...",
            "......");
        var checks = GameSheetSlicer.Check(rgba, w, h, [new GameSheetCell(new Box(1, 1, 4, 2), 0, 3)]);

        Assert.False(Assert.Single(checks, c => c.Check == GameSheetCheck.Trimmed).Passed);
    }

    [Fact]
    public void A_row_whose_pivots_disagree_fails_the_baseline_check()
    {
        var (rgba, w, h) = Sheet(
            "........",
            ".##..##.",
            ".##..##.",
            "........");
        var checks = GameSheetSlicer.Check(rgba, w, h,
            [new GameSheetCell(new Box(1, 1, 2, 2), 0, 3), new GameSheetCell(new Box(5, 1, 2, 2), 0, 2)]);

        Assert.False(Assert.Single(checks, c => c.Check == GameSheetCheck.SharedBaseline).Passed);
    }

    [Fact]
    public void A_sheet_with_no_transparency_is_refused_not_guessed()
    {
        // A painted-in checkerboard or a white page: every pixel is opaque, so
        // nothing on it says where a sprite ends (Q312 decides what to do with it).
        var (rgba, w, h) = Sheet("####", "####", "####");

        var s = GameSheetSlicer.Slice(rgba, w, h);

        Assert.False(s.Passed);
        Assert.Empty(s.Cells);
        Assert.Contains("transparen", s.Refused);
    }

    [Fact]
    public void The_same_sheet_slices_the_same_way_every_time()
    {
        var (rgba, w, h) = Sheet(
            "............",
            ".###....###.",
            ".###++++###.",
            ".###....###.",
            "............");

        Assert.Equal(Rects(GameSheetSlicer.Slice(rgba, w, h)), Rects(GameSheetSlicer.Slice(rgba, w, h)));
    }
}
