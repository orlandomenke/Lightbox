namespace Lightbox.Import.Unity;

/// <summary>Where a grown sheet's new cells go, and how the texture changes size.</summary>
/// <param name="Cells">The grid indices the new frames take, in order.</param>
/// <param name="Width">The texture's width after growing.</param>
/// <param name="Height">The texture's height after growing.</param>
public sealed record UnityGridGrowth(UnityGridSheet Grid, IReadOnlyList<int> Cells, int Width, int Height, int OldWidth, int OldHeight)
{
    /// <summary>
    /// Rows of pixels added at the <b>top</b> of the PNG. Every existing row
    /// moves down by exactly this much, and no column moves.
    /// </summary>
    public int AddedTop => Height - OldHeight;

    /// <summary>A cell's top-left pixel in the grown texture, rows counted from the top.</summary>
    public (int X, int Top) TopLeft(int index)
    {
        var (x, y) = Grid.Cell(index);
        return (x, Height - y - Grid.CellHeight);
    }
}

/// <summary>
/// The fixed-cell grid of a sheet the Unity link grows (Q315, Q319).
/// </summary>
/// <remarks>
/// <para>
/// Unity measures a sprite's rect from the texture's <b>bottom</b>. So cell
/// <c>i</c> is column <c>i mod Columns</c>, row <c>i div Columns</c>, with row 0
/// at the bottom, and its Unity rect never changes as the sheet grows: width is
/// only ever added on the right and rows only on top. In the PNG, whose rows
/// count from the top, growing is therefore one move — every old row lands
/// <see cref="UnityGridGrowth.AddedTop"/> rows lower.
/// </para>
/// <para>
/// A clip of up to <see cref="Columns"/> frames is a single strip; after that
/// the sheet is <see cref="Columns"/> wide and grows a row at a time.
/// docs/DESIGN-unity-link.md "Growing a sheet that starts empty".
/// </para>
/// </remarks>
public sealed record UnityGridSheet(int CellWidth, int CellHeight, int Columns)
{
    /// <summary>A row is as many cells as fit in this, and at least one.</summary>
    public const int RowWidth = 2048;

    /// <summary>The largest cell a new clip may have, on either side.</summary>
    public const int MaxCell = 4096;

    /// <summary>The largest texture Unity imports, on either side.</summary>
    public const int MaxTextureSide = 16384;

    /// <summary>The grid for a new clip's cell size.</summary>
    /// <exception cref="ArgumentOutOfRangeException">A cell no sprite sheet can use.</exception>
    public static UnityGridSheet For(int cellWidth, int cellHeight)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(cellWidth, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(cellHeight, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(cellWidth, MaxCell);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(cellHeight, MaxCell);
        return new UnityGridSheet(cellWidth, cellHeight, Math.Max(1, RowWidth / cellWidth));
    }

    /// <summary>Cell <paramref name="index"/>'s Unity rect origin: its left edge, and its bottom edge measured from the texture's bottom.</summary>
    public (int X, int Y) Cell(int index) => (index % Columns * CellWidth, index / Columns * CellHeight);

    /// <summary>The texture a sheet of <paramref name="cells"/> cells needs; one cell when it has none.</summary>
    public (int Width, int Height) SizeFor(int cells)
    {
        var n = Math.Max(1, cells);
        return (Math.Min(n, Columns) * CellWidth, (n + Columns - 1) / Columns * CellHeight);
    }

    /// <summary>The cell a Unity rect is exactly, or null when it is not one of this grid's.</summary>
    public int? IndexAt(int x, int y, int width, int height)
    {
        if (width != CellWidth || height != CellHeight || x < 0 || y < 0 || x % CellWidth != 0 || y % CellHeight != 0) return null;
        var col = x / CellWidth;
        return col >= Columns ? null : y / CellHeight * Columns + col;
    }

    /// <summary>
    /// Where <paramref name="adding"/> new cells go on a <paramref name="width"/>
    /// × <paramref name="height"/> sheet whose sprites are <paramref name="sprites"/>
    /// (Unity rects), and the size it grows to.
    /// </summary>
    /// <remarks>
    /// A free cell is one no sprite occupies, lowest index first. A sprite the
    /// artist took out of the clip still occupies its cell — a prefab may point
    /// at it — so only one deleted from the <c>.meta</c> frees it.
    /// </remarks>
    /// <exception cref="FormatException">
    /// The sheet is not this grid any more: a sprite off it, a size that is not
    /// whole cells, or growth past what Unity imports.
    /// </exception>
    public UnityGridGrowth Grow(int width, int height, IReadOnlyList<(int X, int Y, int W, int H)> sprites, int adding)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(adding, 0);
        if (width <= 0 || height <= 0 || width % CellWidth != 0 || height % CellHeight != 0 || width > Columns * CellWidth)
            throw new FormatException($"the sheet is {width}×{height}, which is not whole {CellWidth}×{CellHeight} cells {Columns} wide; it is not the grid it was made with");

        var taken = new HashSet<int>();
        foreach (var (x, y, w, h) in sprites)
        {
            if (IndexAt(x, y, w, h) is not { } i || x + w > width || y + h > height)
                throw new FormatException($"a sprite at ({x}, {y}, {w}×{h}) is not on the sheet's {CellWidth}×{CellHeight} grid; the sheet cannot grow around it");
            taken.Add(i);
        }

        var cells = new List<int>(adding);
        for (var i = 0; cells.Count < adding; i++)
            if (!taken.Contains(i)) cells.Add(i);

        var last = Math.Max(cells.Count == 0 ? 0 : cells[^1] + 1, taken.Count == 0 ? 0 : taken.Max() + 1);
        var (needW, needH) = SizeFor(last);
        var (w1, h1) = (Math.Max(width, needW), Math.Max(height, needH));
        if (w1 > MaxTextureSide || h1 > MaxTextureSide)
            throw new FormatException($"growing the sheet to {w1}×{h1} would pass {MaxTextureSide} px, the largest texture Unity imports");
        return new UnityGridGrowth(this, cells, w1, h1, width, height);
    }
}
