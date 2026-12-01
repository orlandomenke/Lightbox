using SkiaSharp;

namespace Lightbox.Import;

/// <summary>What a node in a Krita layer stack is, among the kinds Lightbox reads.</summary>
public enum KraNodeKind
{
    /// <summary>A paint layer: pixels, one drawing per keyframe.</summary>
    Paint,

    /// <summary>A group: a folder of nodes.</summary>
    Group,
}

/// <summary>A drawing standing from <see cref="Time"/> until the next keyframe.</summary>
public sealed record KraKeyframe(int Time, KraDrawing Drawing);

/// <summary>
/// One of a layer's drawings: a pixel file at an offset. Decoded on demand, so
/// a long animation is read a drawing at a time rather than all at once.
/// </summary>
/// <remarks>
/// Two keyframes naming the same file at the same offset — Krita's cloned
/// frames — are given the same <see cref="KraDrawing"/>, which is how the
/// importer knows they are one drawing shown twice rather than two copies.
/// </remarks>
public sealed class KraDrawing
{
    private readonly KraImage _owner;

    internal KraDrawing(KraImage owner, string entry, byte[]? defaultPixel, int offsetX, int offsetY)
    {
        _owner = owner;
        Entry = entry;
        DefaultPixel = defaultPixel;
        OffsetX = offsetX;
        OffsetY = offsetY;
    }

    /// <summary>The pixel file's name inside the archive.</summary>
    public string Entry { get; }

    /// <summary>Where the file's tile coordinates are moved to on the canvas.</summary>
    public int OffsetX { get; }

    /// <inheritdoc cref="OffsetX"/>
    public int OffsetY { get; }

    internal byte[]? DefaultPixel { get; }

    /// <summary>
    /// Whether this drawing is empty: no tiles and a transparent default — the
    /// blank keyframe that ends a hold.
    /// </summary>
    public bool IsBlank =>
        (DefaultPixel is null || DefaultPixel[3] == 0) && KraTiles.HasNoTiles(_owner.ReadPixelHead(Entry));

    /// <summary>
    /// The drawing on a canvas-sized, straight-alpha RGBA bitmap. The caller
    /// owns it. <paramref name="cropped"/> is true when any painted pixel lay
    /// off the canvas — Krita keeps those, a Lightbox drawing cannot.
    /// </summary>
    /// <param name="premultiplied">
    /// Premultiply as the tiles are placed, for a caller that would otherwise
    /// draw the straight pixels onto a premultiplied canvas only to do that.
    /// </param>
    public SKBitmap Decode(out bool cropped, bool premultiplied = false) =>
        KraTiles.Decode(
            _owner.ReadPixelFile(Entry), DefaultPixel, _owner.Width, _owner.Height,
            OffsetX, OffsetY, _owner.MaxTilesPerDrawing, out cropped, premultiplied);
}

/// <summary>
/// A static free transform mask, as the affine matrix that moves the layer's
/// pixels: row-major <c>a, b, tx, c, d, ty</c>, where a point goes to
/// <c>(a·x + b·y + tx, c·x + d·y + ty)</c>.
/// </summary>
public sealed record KraTransform(double A, double B, double Tx, double C, double D, double Ty);

/// <summary>One node of a Krita layer stack, as the file states it.</summary>
public sealed class KraNode
{
    public required string Name { get; init; }

    public required KraNodeKind Kind { get; init; }

    public bool Visible { get; init; } = true;

    public bool Locked { get; init; }

    /// <summary>0 to 1.</summary>
    public double Opacity { get; init; } = 1;

    /// <summary>
    /// Krita's own id for the blend mode (<c>normal</c>, <c>multiply</c>, …),
    /// kept in the source's vocabulary as <see cref="PsdLayer.BlendKey"/> is: the
    /// reader has already refused any id outside <see cref="KraReader.BlendModes"/>.
    /// </summary>
    public string CompositeOp { get; init; } = "normal";

    /// <summary>Folded in Krita's layer panel (groups).</summary>
    public bool Collapsed { get; init; }

    /// <summary>A group's children, bottom first. Empty on a paint layer.</summary>
    public IReadOnlyList<KraNode> Children { get; init; } = [];

    /// <summary>
    /// A paint layer's drawings in time order. A layer that is not animated
    /// has exactly one, at time 0, standing for the whole sequence.
    /// </summary>
    public IReadOnlyList<KraKeyframe> Keyframes { get; init; } = [];

    /// <summary>
    /// Krita's Inherit Alpha: the layer shows only where the layers beneath it
    /// in its group have paint. Stored by Krita as the alpha channel switched
    /// off in <c>channelflags</c> (<c>1110</c>).
    /// </summary>
    public bool InheritAlpha { get; init; }

    /// <summary>Whether the layer is on Krita's timeline with keyframes of its own.</summary>
    public bool Animated { get; init; }

    /// <summary>
    /// The static free transforms to bake into every drawing, or null: the
    /// layer's own mask, then those of the groups around it, as one matrix.
    /// </summary>
    public KraTransform? Transform { get; internal set; }
}

/// <summary>A <c>.kra</c>, read: canvas, timing and the layer stack.</summary>
/// <remarks>
/// Holds the archive open so drawings can be decoded one at a time; dispose it
/// when the import is done.
/// </remarks>
public sealed class KraImage : IDisposable
{
    private readonly Func<string, byte[]> _read;
    private readonly Func<string, byte[]> _head;
    private readonly IDisposable? _archive;

    internal KraImage(int width, int height, Func<string, byte[]> read, Func<string, byte[]> head, IDisposable? archive)
    {
        Width = width;
        Height = height;
        _read = read;
        _head = head;
        _archive = archive;
        // Every tile a canvas-sized drawing could have, four times over: room
        // for a layer that runs off the canvas, and a bound on a hostile count.
        var across = (long)(width + KraTiles.TileSide - 1) / KraTiles.TileSide;
        var down = (long)(height + KraTiles.TileSide - 1) / KraTiles.TileSide;
        MaxTilesPerDrawing = (int)Math.Min(int.MaxValue, Math.Max(1024, across * down * 4));
    }

    public string Name { get; internal set; } = "";

    public int Width { get; }

    public int Height { get; }

    /// <summary>Frames per second; 24 when the file has no animation block.</summary>
    public int Fps { get; internal set; } = 24;

    /// <summary>
    /// The frame Krita was on when it saved — the one its own
    /// <c>mergedimage.png</c> shows, which is what makes that picture a
    /// reference to check an import against. Null for a still image.
    /// </summary>
    public int? CurrentTime { get; internal set; }

    /// <summary>Krita's play range, inclusive, or null for a still image.</summary>
    public (int From, int To)? Range { get; internal set; }

    /// <summary>The top-level nodes, bottom first.</summary>
    public IReadOnlyList<KraNode> Layers { get; internal set; } = [];

    /// <summary>What was read but not carried across, in the artist's words.</summary>
    public IReadOnlyList<string> Notes { get; internal set; } = [];

    internal int MaxTilesPerDrawing { get; }

    internal byte[] ReadPixelFile(string entry) => _read(entry);

    internal byte[] ReadPixelHead(string entry) => _head(entry);

    /// <summary>Every paint layer, at any depth.</summary>
    public IEnumerable<KraNode> PaintLayers() => Walk(Layers).Where(n => n.Kind == KraNodeKind.Paint);

    private static IEnumerable<KraNode> Walk(IEnumerable<KraNode> nodes)
    {
        foreach (var node in nodes)
        {
            yield return node;
            foreach (var child in Walk(node.Children)) yield return child;
        }
    }

    public void Dispose() => _archive?.Dispose();
}

/// <summary>One reason a <c>.kra</c> was refused, and the Krita step that fixes it.</summary>
public sealed record KraUnsupported(string Feature, string? LayerName, string Remedy)
{
    public override string ToString() =>
        LayerName is null ? $"{Feature} — {Remedy}" : $"{Feature} on \"{LayerName}\" — {Remedy}";
}

/// <summary>
/// A <c>.kra</c> that read cleanly and uses things Lightbox has no model for —
/// every one of them, collected before this is thrown, as
/// <see cref="PsdUnsupportedException"/> does and for the same reason.
/// </summary>
public sealed class KraUnsupportedException(IReadOnlyList<KraUnsupported> reasons)
    : Exception(Describe(reasons))
{
    public IReadOnlyList<KraUnsupported> Reasons { get; } = reasons;

    private static string Describe(IReadOnlyList<KraUnsupported> reasons) =>
        $"This Krita file uses {reasons.Count} feature{(reasons.Count == 1 ? "" : "s")} "
        + "Lightbox cannot represent:\n" + string.Join("\n", reasons.Select(r => "  • " + r));
}
