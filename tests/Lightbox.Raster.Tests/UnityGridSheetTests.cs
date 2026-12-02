using Lightbox.Import.Unity;

namespace Lightbox.Raster.Tests;

/// <summary>
/// The layout of a sheet the Unity link grows (Q315, Q319): a fixed-cell grid
/// whose rects never move. Unity measures rects from the texture's bottom, so
/// the sheet widens to the right and then grows rows on top.
/// docs/DESIGN-unity-link.md "Growing a sheet that starts empty".
/// </summary>
public class UnityGridSheetTests
{
    [Theory]
    [InlineData(32, 64)]
    [InlineData(100, 20)]
    [InlineData(2048, 1)]
    [InlineData(3000, 1)]
    public void A_row_holds_as_many_cells_as_fit_in_2048_pixels_and_at_least_one(int cellWidth, int columns) =>
        Assert.Equal(columns, UnityGridSheet.For(cellWidth, 16).Columns);

    [Fact]
    public void A_short_clip_is_one_strip_that_widens_then_rows_are_added()
    {
        var grid = new UnityGridSheet(10, 20, 4);
        Assert.Equal((10, 20), grid.SizeFor(0));   // an empty clip is one transparent cell
        Assert.Equal((10, 20), grid.SizeFor(1));
        Assert.Equal((30, 20), grid.SizeFor(3));
        Assert.Equal((40, 20), grid.SizeFor(4));
        Assert.Equal((40, 40), grid.SizeFor(5));
        Assert.Equal((40, 60), grid.SizeFor(9));
    }

    [Fact]
    public void Cells_count_left_to_right_from_the_bottom_row_up()
    {
        var grid = new UnityGridSheet(10, 20, 4);
        Assert.Equal((0, 0), grid.Cell(0));
        Assert.Equal((30, 0), grid.Cell(3));
        Assert.Equal((0, 20), grid.Cell(4));
        Assert.Equal((10, 40), grid.Cell(9));
        Assert.Equal(9, grid.IndexAt(10, 40, 10, 20));
        Assert.Null(grid.IndexAt(11, 40, 10, 20));   // off the grid
        Assert.Null(grid.IndexAt(10, 40, 10, 21));   // another size
        Assert.Null(grid.IndexAt(40, 0, 10, 20));    // past the last column
    }

    /// <summary>
    /// The hard requirement: from any size to any larger one, every existing
    /// cell keeps its Unity rect, and in the PNG (top-left rows) its pixels sit
    /// exactly <see cref="UnityGridGrowth.AddedTop"/> rows lower and not a
    /// column across — so copying the old rows down by that much is the whole move.
    /// </summary>
    [Fact]
    public void Growing_never_moves_an_existing_cell()
    {
        var grid = new UnityGridSheet(4, 6, 3);
        for (var n = 0; n <= 10; n++)
        for (var adding = 1; adding <= 8; adding++)
        {
            var (w0, h0) = grid.SizeFor(n);
            var sprites = Enumerable.Range(0, n).Select(i => (grid.Cell(i).X, grid.Cell(i).Y, 4, 6)).ToList();
            var g = grid.Grow(w0, h0, sprites, adding);

            Assert.Equal(Enumerable.Range(n, adding), g.Cells);
            Assert.Equal(grid.SizeFor(n + adding), (g.Width, g.Height));
            Assert.True(g.Width >= w0 && g.Height >= h0, "a sheet never shrinks");
            for (var i = 0; i < n; i++)
            {
                var (x, y) = grid.Cell(i);
                var topBefore = h0 - y - 6;
                var topAfter = g.Height - y - 6;
                Assert.Equal(topBefore + g.AddedTop, topAfter);
                Assert.Equal((x, topAfter), g.TopLeft(i));
            }
            foreach (var i in g.Cells)
            {
                var (x, top) = g.TopLeft(i);
                Assert.InRange(x + 4, 4, g.Width);
                Assert.InRange(top, 0, g.Height - 6);
                // A new cell lands in pixels that did not exist, or that no sprite owned.
                Assert.DoesNotContain(sprites, s => s.Item1 == grid.Cell(i).X && s.Item2 == grid.Cell(i).Y);
            }
        }
    }

    [Fact]
    public void New_frames_take_the_lowest_free_cells()
    {
        var grid = new UnityGridSheet(4, 4, 3);
        // Cell 2 has no sprite (deleted in Unity's Sprite Editor): it is free.
        var sprites = new[] { 0, 1, 3 }.Select(i => (grid.Cell(i).X, grid.Cell(i).Y, 4, 4)).ToList();
        var g = grid.Grow(12, 8, sprites, 2);
        Assert.Equal([2, 4], g.Cells);
        Assert.Equal((12, 8), (g.Width, g.Height));
        Assert.Equal(0, g.AddedTop);
    }

    [Fact]
    public void A_sprite_off_the_grid_or_a_sheet_of_another_size_is_refused()
    {
        var grid = new UnityGridSheet(4, 4, 3);
        var off = Assert.Throws<FormatException>(() => grid.Grow(12, 4, [(5, 0, 4, 4)], 1));
        Assert.Contains("not on the sheet's 4×4 grid", off.Message);
        Assert.Throws<FormatException>(() => grid.Grow(13, 4, [], 1));   // not whole cells wide
        Assert.Throws<FormatException>(() => grid.Grow(12, 5, [], 1));   // not whole cells tall
        Assert.Throws<FormatException>(() => grid.Grow(16, 4, [], 1));   // wider than its columns

        // Unity imports nothing taller than 16384 px: the fifth 4096 px row would be.
        var tall = UnityGridSheet.For(4096, 4096);
        var full = Enumerable.Range(0, 4).Select(i => (0, i * 4096, 4096, 4096)).ToList();
        var past = Assert.Throws<FormatException>(() => tall.Grow(4096, 16384, full, 1));
        Assert.Contains("16384", past.Message);
    }

    [Theory]
    [InlineData(0, 8)]
    [InlineData(8, 0)]
    [InlineData(4097, 8)]
    public void A_cell_size_no_sprite_sheet_can_use_is_refused(int w, int h) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => UnityGridSheet.For(w, h));
}
