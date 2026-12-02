namespace Lightbox.Core.Timeline;

/// <summary>The settings one slicing attempt was cut with.</summary>
/// <param name="AlphaFloor">Alpha at or below this is background for the cut.</param>
/// <param name="Gap">Ink this many empty pixels apart, or closer, is one part.</param>
/// <param name="MergeDetached">
/// A small part (a spark, a slash, a dropped hand) joins the figure nearest
/// it instead of becoming a sprite of its own or being dropped.
/// </param>
public readonly record struct GameSheetSettings(byte AlphaFloor, int Gap, bool MergeDetached);

/// <summary>One sprite: a rect trimmed to its ink, and the row's ground under it.</summary>
/// <param name="Rect">Sheet pixels, top-left origin.</param>
/// <param name="Row">Which row of the sheet, top first — usually one animation.</param>
/// <param name="Baseline">
/// The row's foot baseline: the sheet y (top-left origin) of the ground most
/// figures in the row stand on. A jumping figure's rect ends above it; a slash
/// dipping below the feet ends under it.
/// </param>
/// <param name="PivotX">
/// Across the rect from its left, Unity's convention: where the figure's weight
/// is — the middle of the solid ink in its lowest quarter, its feet — rather
/// than the rect's middle, which a punch or a trail drags sideways.
/// </param>
/// <param name="Grounded">
/// False for a row with no common ground — fireballs, explosions — whose
/// pivots sit at each sprite's centre (Q317): a growing blast pinned to a
/// "ground" would hop up and down as it played.
/// </param>
public sealed record GameSheetCell(Box Rect, int Row, int Baseline, double PivotX = 0.5, bool Grounded = true)
{
    /// <summary>
    /// Pivot up the rect from its bottom, Unity's convention: the row's
    /// baseline — zero for a figure standing on it, negative for one in the
    /// air — or the middle for an effect.
    /// </summary>
    public double PivotY => Grounded ? (Rect.Bottom - Baseline) / (double)Rect.Height : 0.5;

    /// <summary>The pivot's sheet y, top-left origin: <see cref="Baseline"/> for a grounded row.</summary>
    public double PivotPixelY => Rect.Bottom - PivotY * Rect.Height;
}

/// <summary>What a slicing is checked for, each one a way a real slicer got a real sheet wrong.</summary>
public enum GameSheetCheck
{
    /// <summary>No two rects share a pixel, so writing one sprite cannot change another.</summary>
    NoOverlap,

    /// <summary>At most 2% of the drawing (by how much it shows) is in no rect.</summary>
    Coverage,

    /// <summary>No rect holds two figures side by side.</summary>
    OneFigurePerRect,

    /// <summary>Every rect's four edges touch ink: trimmed to its content.</summary>
    Trimmed,

    /// <summary>
    /// Every pivot in a row sits on the ground most of the row stands on,
    /// worked out again from the rects; a row with none is pivoted at centres.
    /// </summary>
    SharedBaseline,
}

/// <param name="Share">For coverage, the alpha-weighted share of the drawing in no rect; otherwise 0.</param>
public sealed record GameSheetCheckResult(GameSheetCheck Check, bool Passed, string Detail, double Share = 0);

/// <summary>One try: the settings, what came out, and which checks it failed.</summary>
public sealed record GameSheetAttempt(GameSheetSettings Settings, int Cells, IReadOnlyList<GameSheetCheckResult> Failed);

/// <summary>A slicing and the evidence for it.</summary>
/// <param name="Cells">Reading order: top row first, left to right.</param>
/// <param name="Settings">What the kept attempt was cut with.</param>
/// <param name="Checks">Every check on the kept attempt, passed or not.</param>
/// <param name="Attempts">Every attempt in the order made; the kept one is among them.</param>
/// <param name="Refused">Why the sheet was not sliced at all, or null.</param>
public sealed record GameSheetSlicing(
    IReadOnlyList<GameSheetCell> Cells,
    GameSheetSettings Settings,
    IReadOnlyList<GameSheetCheckResult> Checks,
    IReadOnlyList<GameSheetAttempt> Attempts,
    string? Refused)
{
    public bool Passed => Refused is null && Cells.Count > 0 && Checks.All(c => c.Passed);

    /// <summary>Rows with no common ground, pivoted at their sprites' centres (Q317), top first.</summary>
    public IReadOnlyList<int> EffectRows => Cells.Where(c => !c.Grounded).Select(c => c.Row).Distinct().Order().ToList();
}

/// <summary>
/// Cutting a game's sprite sheet into sprites, checking the answer, and trying
/// again with other settings until the checks pass (Q309).
/// </summary>
/// <remarks>
/// <para>
/// Not <see cref="StripSlicer"/>. A reference strip's cells must tile the sheet
/// so a drawing keeps its place inside its cell; a game sprite is the other
/// way round: trimmed to its ink, with the pivot carrying where it stands.
/// Both find the same blobs, and differ in everything after.
/// </para>
/// <para>
/// The checks are judged against fixed references, never against the attempt's
/// own settings — otherwise raising the noise floor would "cover" a drawing by
/// no longer seeing it. Coverage is weighted by alpha, so a halo that is
/// barely there counts for as little as it shows.
/// </para>
/// <para>
/// Pure and deterministic: the same pixels give the same slicing, which is
/// what lets the artist confirm a picture and get exactly that in the
/// <c>.meta</c>.
/// </para>
/// </remarks>
public static class GameSheetSlicer
{
    /// <summary>What counts as drawing for the checks: the reference strip's documented floor.</summary>
    public const byte ReferenceFloor = SliceOptions.DefaultAlpha;

    /// <summary>Solid ink, for telling two figures apart through a halo that joins them.</summary>
    public const byte SolidFloor = 128;

    /// <summary>The most of the drawing, weighted by alpha, that may be in no rect.</summary>
    public const double MaxUncovered = 0.02;

    /// <summary>Where every search starts: the usual floor, no gap, detached parts joined.</summary>
    public static readonly GameSheetSettings Start = new(ReferenceFloor, 0, true);

    private static readonly byte[] Floors = [8, 16, 32, 64, 128];
    private const int MaxGap = 6;
    private const int MaxAttempts = 40;

    /// <summary>Slice, check, and retry until the checks pass or the settings run out.</summary>
    /// <param name="rgba">Row-major, unpremultiplied RGBA.</param>
    public static GameSheetSlicing Slice(ReadOnlySpan<byte> rgba, int width, int height)
    {
        if (width <= 0 || height <= 0 || rgba.Length < width * height * 4)
            return new GameSheetSlicing([], Start, [], [], "the sheet has no pixels");
        if (NoTransparency(rgba, width, height) is { } why)
            return new GameSheetSlicing([], Start, [], [], why);

        var attempts = new List<GameSheetAttempt>();
        var tried = new Dictionary<GameSheetSettings, (List<GameSheetCell> Cells, List<GameSheetCheckResult> Checks)>();
        (List<GameSheetCell> Cells, List<GameSheetCheckResult> Checks) Try(GameSheetSettings s, ReadOnlySpan<byte> pixels)
        {
            var cells = Cut(pixels, width, height, s);
            var checks = Check(pixels, width, height, cells);
            attempts.Add(new GameSheetAttempt(s, cells.Count, checks.Where(c => !c.Passed).ToList()));
            return tried[s] = (cells, checks);
        }

        // Best first: from the current settings, try every step its failures
        // point to and move to whichever fails least, so a halo is answered
        // by the floor and an over-eager join by not joining — whichever the
        // sheet actually needs, rather than whichever is listed first.
        var settings = Start;
        var current = Try(settings, rgba);
        var best = (Settings: settings, current.Cells, current.Checks);
        while (Failures(current.Checks) > 0 && attempts.Count < MaxAttempts)
        {
            var steps = Next(settings, current.Checks.Where(c => !c.Passed).ToList())
                .Where(n => !tried.ContainsKey(n)).Distinct().Take(3).ToList();
            if (steps.Count == 0) break;
            var scored = new List<(GameSheetSettings Settings, List<GameSheetCell> Cells, List<GameSheetCheckResult> Checks)>();
            foreach (var step in steps)
            {
                if (attempts.Count >= MaxAttempts) break;
                var r = Try(step, rgba);
                scored.Add((step, r.Cells, r.Checks));
                if (Failures(r.Checks) == 0) break;
            }
            if (scored.Count == 0) break;
            var pick = scored.OrderBy(x => Failures(x.Checks)).ThenBy(x => Uncovered(x.Checks)).First();
            (settings, current) = (pick.Settings, (pick.Cells, pick.Checks));
            if (Failures(pick.Checks) < Failures(best.Checks)
                || (Failures(pick.Checks) == Failures(best.Checks) && Uncovered(pick.Checks) < Uncovered(best.Checks)))
                best = pick;
        }
        if (best.Cells.Count == 0) best = (Start, [], best.Checks);
        return new GameSheetSlicing(best.Cells, best.Settings, best.Checks, attempts, null);
    }

    private static int Failures(List<GameSheetCheckResult> checks) => checks.Count(c => !c.Passed);

    private static double Uncovered(List<GameSheetCheckResult> checks) =>
        checks.FirstOrDefault(c => c.Check == GameSheetCheck.Coverage)?.Share ?? 0;

    /// <summary>
    /// Where to go from settings that failed: each failure points one way. Two
    /// figures in a rect, or rects crossing, mean too much was joined — raise
    /// the floor (a halo), then narrow the gap, then stop joining parts. Ink in
    /// no rect means too little was — join parts, widen the gap, lower the floor.
    /// </summary>
    private static IEnumerable<GameSheetSettings> Next(GameSheetSettings s, List<GameSheetCheckResult> failed)
    {
        var tooMuch = failed.Any(f => f.Check is GameSheetCheck.OneFigurePerRect or GameSheetCheck.NoOverlap);
        var tooLittle = failed.Any(f => f.Check == GameSheetCheck.Coverage);
        var floor = Array.IndexOf(Floors, s.AlphaFloor);
        if (tooMuch)
        {
            if (floor >= 0 && floor + 1 < Floors.Length) yield return s with { AlphaFloor = Floors[floor + 1] };
            if (s.Gap > 0) yield return s with { Gap = s.Gap - 1 };
            if (s.MergeDetached) yield return s with { MergeDetached = false };
        }
        if (tooLittle)
        {
            if (!s.MergeDetached) yield return s with { MergeDetached = true };
            if (s.Gap < MaxGap) yield return s with { Gap = s.Gap + 1 };
            if (floor > 0) yield return s with { AlphaFloor = Floors[floor - 1] };
        }
        // Both at once can circle; a wider sweep from the start breaks the tie.
        foreach (var f in Floors)
            for (var g = 0; g <= MaxGap; g++)
            {
                yield return new GameSheetSettings(f, g, true);
                yield return new GameSheetSettings(f, g, false);
            }
    }

    /// <summary>
    /// A sheet whose every corner is opaque, or that is nine-tenths ink, has
    /// nothing to cut on: a painted checkerboard or a white page.
    /// </summary>
    private static string? NoTransparency(ReadOnlySpan<byte> rgba, int width, int height)
    {
        var corners = new[] { 0, width - 1, (height - 1) * width, height * width - 1 };
        var opaqueCorners = 0;
        foreach (var c in corners)
            if (rgba[c * 4 + 3] > ReferenceFloor) opaqueCorners++;
        if (opaqueCorners == corners.Length)
            return "the sheet has no real transparency: every corner is opaque, so nothing says where a sprite ends";
        var ink = 0;
        for (var i = 0; i < width * height; i++)
            if (rgba[i * 4 + 3] > ReferenceFloor) ink++;
        return ink > 0.9 * width * height
            ? "the sheet has no real transparency: nine-tenths of it is opaque"
            : ink == 0 ? "the sheet is empty: nothing on it is above the transparency floor" : null;
    }

    // ---- the cut ---------------------------------------------------------------------

    /// <summary>One attempt: find the parts, join or drop the small ones, trim, group rows, set pivots.</summary>
    public static List<GameSheetCell> Cut(ReadOnlySpan<byte> rgba, int width, int height, GameSheetSettings settings)
    {
        var occupied = Mask(rgba, width, height, settings.AlphaFloor);
        var parts = Parts(occupied, width, height, settings.Gap);
        if (parts.Count == 0) return [];

        // "Small" is relative to the figures on this sheet, as in FigureFinder.
        var scale = Scale(parts.Select(p => p.Count));
        var figures = parts.Where(p => p.Count >= scale * 0.25).Select(p => (p.Box, p.Count)).ToList();
        foreach (var part in parts.Where(p => p.Count < scale * 0.25))
        {
            // Only a figure the part sits beside — sharing some of its height —
            // or one it all but touches. A spark under a figure is as likely to
            // belong to the next row down, and joining it there stacks two
            // drawings in one rect.
            var nearest = -1;
            var distance = int.MaxValue;
            for (var i = 0; i < figures.Count; i++)
            {
                var f = figures[i].Box;
                var d = Distance(part.Box, f);
                var beside = Math.Min(part.Box.Bottom, f.Bottom) > Math.Max(part.Box.Y, f.Y);
                if (!beside && d > settings.Gap + 1) continue;
                if (d >= distance) continue;
                // Nor one whose rect it would stretch over a neighbour's: on a
                // row of explosions, a spark between two bursts belongs to
                // neither strongly enough to put one rect across both.
                var grown = f.Union(part.Box);
                var crosses = false;
                for (var j = 0; j < figures.Count && !crosses; j++)
                    crosses = j != i && Intersects(grown, figures[j].Box);
                if (!crosses) (nearest, distance) = (i, d);
            }
            var reach = nearest < 0 ? 0 : Math.Max(settings.Gap + 1, Math.Max(figures[nearest].Box.Width, figures[nearest].Box.Height) / 2);
            if (settings.MergeDetached && nearest >= 0 && distance <= reach)
                figures[nearest] = (figures[nearest].Box.Union(part.Box), figures[nearest].Count + part.Count);
            else if (part.Count >= scale * 0.1)
                figures.Add((part.Box, part.Count));
            // else: a speck, dropped. Coverage says whether too much went this way.
        }

        return Rows(rgba, width, figures.Select(f => f.Box).ToList());
    }

    /// <summary>Group into rows by vertical overlap, give each row its ground, and order for reading.</summary>
    private static List<GameSheetCell> Rows(ReadOnlySpan<byte> rgba, int width, List<Box> boxes)
    {
        var rows = new List<(int Top, int Bottom, List<Box> Boxes)>();
        foreach (var box in boxes.OrderBy(b => b.Y).ThenBy(b => b.X))
        {
            var joined = false;
            for (var r = 0; r < rows.Count; r++)
            {
                var (top, bottom, members) = rows[r];
                var overlap = Math.Min(bottom, box.Bottom) - Math.Max(top, box.Y);
                if (overlap <= 0 || overlap < 0.25 * Math.Min(bottom - top, box.Height)) continue;
                members.Add(box);
                rows[r] = (Math.Min(top, box.Y), Math.Max(bottom, box.Bottom), members);
                joined = true;
                break;
            }
            if (!joined) rows.Add((box.Y, box.Bottom, [box]));
        }

        var cells = new List<GameSheetCell>();
        var index = 0;
        foreach (var row in rows.OrderBy(r => r.Top))
        {
            var ground = Ground(row.Boxes);
            foreach (var box in row.Boxes.OrderBy(b => b.X))
                cells.Add(ground is { } g
                    ? new GameSheetCell(box, index, g, FeetX(rgba, width, box))
                    : new GameSheetCell(box, index, row.Boxes.Max(b => b.Bottom), 0.5, Grounded: false));
            index++;
        }
        return cells;
    }

    /// <summary>
    /// The ground a row stands on: the bottom edge at least half its sprites
    /// end on, within a twentieth of a typical sprite's height — the lowest
    /// such edge when there are two. Null for a row with no common ground.
    /// </summary>
    /// <remarks>
    /// Not the lowest pixel in the row: one slash or dust puff below the feet
    /// would lift every other figure off the ground by its depth, silently.
    /// And not every row has one: a row of bursts each ending somewhere else
    /// is effects, pivoted at their centres (Q317).
    /// </remarks>
    internal static int? Ground(IReadOnlyList<Box> boxes)
    {
        var heights = boxes.Select(b => b.Height).Order().ToList();
        var tolerance = Math.Max(1, (int)Math.Round(heights[heights.Count / 2] * 0.05));
        int? best = null;
        var most = 0;
        foreach (var b in boxes.Select(x => x.Bottom).Distinct().OrderByDescending(x => x))
        {
            var standing = boxes.Count(x => x.Bottom <= b && x.Bottom >= b - tolerance);
            if (standing > most) (best, most) = (b, standing);
        }
        return most * 2 >= boxes.Count ? best : null;
    }

    /// <summary>The first few rects, as an artist finds them on the picture: x,y w×h.</summary>
    private static string Name(List<Box> boxes) =>
        string.Join(", ", boxes.Take(4).Select(b => $"{b.X},{b.Y} {b.Width}×{b.Height}")) + (boxes.Count > 4 ? ", …" : "");

    /// <summary>
    /// The pivot across a rect: the middle of the solid ink in its lowest
    /// quarter, normalised; the rect's middle when that band holds none.
    /// </summary>
    private static double FeetX(ReadOnlySpan<byte> rgba, int width, Box box)
    {
        var band = Math.Max(1, box.Height / 4);
        int left = int.MaxValue, right = -1;
        for (var y = box.Bottom - band; y < box.Bottom; y++)
        for (var x = box.X; x < box.Right; x++)
        {
            if (rgba[(y * width + x) * 4 + 3] <= SolidFloor) continue;
            left = Math.Min(left, x);
            right = Math.Max(right, x);
        }
        return right < 0 ? 0.5 : ((left + right + 1) / 2.0 - box.X) / box.Width;
    }

    private static bool Intersects(Box a, Box b) => a.X < b.Right && b.X < a.Right && a.Y < b.Bottom && b.Y < a.Bottom;

    private static int Distance(Box a, Box b)
    {
        var dx = Math.Max(0, Math.Max(a.X - b.Right, b.X - a.Right));
        var dy = Math.Max(0, Math.Max(a.Y - b.Bottom, b.Y - a.Bottom));
        return Math.Max(dx, dy);
    }

    /// <summary>The size of a typical figure: the median of the parts that are not specks.</summary>
    private static double Scale(IEnumerable<int> counts)
    {
        var all = counts.ToList();
        var max = all.Max();
        var big = all.Where(c => c >= max * 0.02).Order().ToList();
        return big[big.Count / 2];
    }

    private static bool[] Mask(ReadOnlySpan<byte> rgba, int width, int height, byte floor)
    {
        var mask = new bool[width * height];
        for (var i = 0; i < mask.Length; i++) mask[i] = rgba[i * 4 + 3] > floor;
        return mask;
    }

    /// <summary>
    /// Connected ink, where ink at most <paramref name="gap"/> empty pixels
    /// apart is connected. Exactly that: each pixel is grown into the box up
    /// and left of it, <paramref name="gap"/> wide, and two such boxes touch
    /// precisely when their pixels are within gap + 1 of each other.
    /// </summary>
    private static List<(Box Box, int Count)> Parts(bool[] occupied, int width, int height, int gap)
    {
        var grown = occupied;
        if (gap > 0)
        {
            var across = new bool[occupied.Length];
            for (var y = 0; y < height; y++)
            {
                var run = int.MinValue;
                for (var x = width - 1; x >= 0; x--)
                {
                    if (occupied[y * width + x]) run = x;
                    across[y * width + x] = run != int.MinValue && run - x <= gap;
                }
            }
            grown = new bool[occupied.Length];
            for (var x = 0; x < width; x++)
            {
                var run = int.MinValue;
                for (var y = height - 1; y >= 0; y--)
                {
                    if (across[y * width + x]) run = y;
                    grown[y * width + x] = run != int.MinValue && run - y <= gap;
                }
            }
        }

        var label = new int[occupied.Length];
        var stack = new Stack<int>();
        var next = 0;
        for (var start = 0; start < grown.Length; start++)
        {
            if (!grown[start] || label[start] != 0) continue;
            label[start] = ++next;
            stack.Push(start);
            while (stack.Count > 0)
            {
                var i = stack.Pop();
                var (x, y) = (i % width, i / width);
                for (var dy = -1; dy <= 1; dy++)
                for (var dx = -1; dx <= 1; dx++)
                {
                    var (nx, ny) = (x + dx, y + dy);
                    if (nx < 0 || ny < 0 || nx >= width || ny >= height) continue;
                    var n = ny * width + nx;
                    if (!grown[n] || label[n] != 0) continue;
                    label[n] = next;
                    stack.Push(n);
                }
            }
        }

        // The box is the ink's, never the grown mask's: trimmed to content.
        var minX = new int[next + 1];
        var minY = new int[next + 1];
        var maxX = new int[next + 1];
        var maxY = new int[next + 1];
        var count = new int[next + 1];
        Array.Fill(minX, int.MaxValue);
        Array.Fill(minY, int.MaxValue);
        Array.Fill(maxX, -1);
        Array.Fill(maxY, -1);
        for (var i = 0; i < occupied.Length; i++)
        {
            if (!occupied[i]) continue;
            var l = label[i];
            var (x, y) = (i % width, i / width);
            minX[l] = Math.Min(minX[l], x);
            minY[l] = Math.Min(minY[l], y);
            maxX[l] = Math.Max(maxX[l], x);
            maxY[l] = Math.Max(maxY[l], y);
            count[l]++;
        }
        var parts = new List<(Box, int)>();
        for (var l = 1; l <= next; l++)
            if (count[l] > 0) parts.Add((new Box(minX[l], minY[l], maxX[l] - minX[l] + 1, maxY[l] - minY[l] + 1), count[l]));
        return parts;
    }

    // ---- the checks ------------------------------------------------------------------

    /// <summary>Judge a slicing of this sheet, whoever made it.</summary>
    public static List<GameSheetCheckResult> Check(ReadOnlySpan<byte> rgba, int width, int height, IReadOnlyList<GameSheetCell> cells)
    {
        var results = new List<GameSheetCheckResult>();

        var overlaps = 0;
        var crossing = new List<Box>();
        for (var i = 0; i < cells.Count; i++)
        for (var j = i + 1; j < cells.Count; j++)
        {
            var (a, b) = (cells[i].Rect, cells[j].Rect);
            if (!Intersects(a, b)) continue;
            overlaps++;
            if (!crossing.Contains(a)) crossing.Add(a);
        }
        results.Add(new(GameSheetCheck.NoOverlap, overlaps == 0,
            overlaps == 0 ? "no rects overlap" : $"{overlaps} pair(s) of rects overlap: {Name(crossing)}"));

        var inside = new bool[width * height];
        foreach (var c in cells)
            for (var y = Math.Max(0, c.Rect.Y); y < Math.Min(height, c.Rect.Bottom); y++)
            for (var x = Math.Max(0, c.Rect.X); x < Math.Min(width, c.Rect.Right); x++)
                inside[y * width + x] = true;
        long total = 0, outside = 0;
        for (var i = 0; i < inside.Length; i++)
        {
            var a = rgba[i * 4 + 3];
            if (a <= ReferenceFloor) continue;
            total += a;
            if (!inside[i]) outside += a;
        }
        var share = total == 0 ? 0 : outside / (double)total;
        results.Add(new(GameSheetCheck.Coverage, share <= MaxUncovered,
            $"{share * 100:0.#}% of the drawing is in no rect", share));

        var crowded = new List<Box>();
        var loose = new List<Box>();
        foreach (var c in cells)
        {
            if (FiguresIn(rgba, width, c.Rect) > 1) crowded.Add(c.Rect);
            if (!Trimmed(rgba, width, height, c.Rect)) loose.Add(c.Rect);
        }
        results.Add(new(GameSheetCheck.OneFigurePerRect, crowded.Count == 0,
            crowded.Count == 0 ? "one figure per rect" : $"{crowded.Count} rect(s) hold several figures: {Name(crowded)}"));
        results.Add(new(GameSheetCheck.Trimmed, loose.Count == 0,
            loose.Count == 0 ? "every rect is trimmed to its ink" : $"{loose.Count} rect(s) have an empty edge: {Name(loose)}"));

        // The ground worked out again from the rects alone: a grounded row's
        // pivots must sit on it, and a row pivoted at centres must have none.
        var adrift = new List<int>();
        foreach (var row in cells.GroupBy(c => c.Row))
        {
            var ground = Ground(row.Select(c => c.Rect).ToList());
            var ok = ground is { } g
                ? row.All(c => c.Grounded && c.Baseline == g && Math.Abs(c.PivotPixelY - g) < 1e-6)
                : row.All(c => !c.Grounded && c.PivotY == 0.5 && c.PivotX == 0.5);
            if (!ok) adrift.Add(row.Key);
        }
        results.Add(new(GameSheetCheck.SharedBaseline, adrift.Count == 0,
            adrift.Count == 0 ? "each row's pivots sit on the ground most of it stands on (effects rows: centred)"
                : $"row(s) {string.Join(", ", adrift.Take(6).Select(r => r + 1))} have pivots off the ground most of the row stands on"));
        return results;
    }

    /// <summary>
    /// Figures in one rect: connected pieces of solid ink each at least a
    /// quarter as heavy as the heaviest, two of which sit side by side or one
    /// above the other with clear space between. Solid ink, because the faint
    /// halo that joined them is what put them in one rect; whole pieces rather
    /// than runs of columns, because an explosion drawn as a ring of fragments
    /// has empty columns through it and is still one drawing.
    /// </summary>
    private static int FiguresIn(ReadOnlySpan<byte> rgba, int width, Box rect)
    {
        if (rect.Width <= 0 || rect.Height <= 0) return 0;
        var solid = new bool[rect.Width * rect.Height];
        for (var y = 0; y < rect.Height; y++)
        for (var x = 0; x < rect.Width; x++)
            solid[y * rect.Width + x] = rgba[((rect.Y + y) * width + rect.X + x) * 4 + 3] > SolidFloor;
        var pieces = Parts(solid, rect.Width, rect.Height, 0);
        if (pieces.Count < 2) return pieces.Count;
        var heaviest = pieces.Max(p => p.Count);
        var heavy = pieces.Where(p => p.Count >= heaviest * 0.25).Select(p => p.Box).ToList();
        for (var i = 0; i < heavy.Count; i++)
        for (var j = i + 1; j < heavy.Count; j++)
        {
            var (a, b) = (heavy[i], heavy[j]);
            var apartAcross = a.Right <= b.X || b.Right <= a.X;
            var apartDown = a.Bottom <= b.Y || b.Bottom <= a.Y;
            if (apartAcross || apartDown) return heavy.Count;
        }
        return 1;
    }

    private static bool Trimmed(ReadOnlySpan<byte> rgba, int width, int height, Box r)
    {
        if (r.Width <= 0 || r.Height <= 0 || r.X < 0 || r.Y < 0 || r.Right > width || r.Bottom > height) return false;
        bool left = false, right = false, top = false, bottom = false;
        for (var y = r.Y; y < r.Bottom; y++)
        {
            left |= rgba[(y * width + r.X) * 4 + 3] > ReferenceFloor;
            right |= rgba[(y * width + r.Right - 1) * 4 + 3] > ReferenceFloor;
        }
        for (var x = r.X; x < r.Right; x++)
        {
            top |= rgba[(r.Y * width + x) * 4 + 3] > ReferenceFloor;
            bottom |= rgba[((r.Bottom - 1) * width + x) * 4 + 3] > ReferenceFloor;
        }
        return left && right && top && bottom;
    }
}
