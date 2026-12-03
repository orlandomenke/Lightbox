using Lightbox.Core.Documents;
using Lightbox.Import.Unity;
using SkiaSharp;

namespace Lightbox.App.Services;

/// <summary>Choices the artist makes about one write-back.</summary>
public sealed record GameWriteBackOptions
{
    /// <summary>
    /// Ink past a frame's cell is cut off rather than stopping the write. Off by
    /// default: the artist is told first, and chooses.
    /// </summary>
    public bool ClipOverflow { get; init; }

    /// <summary>
    /// Where each texture is copied before it is replaced — outside the game
    /// project, so Unity never imports a backup. Each write makes a new folder
    /// of its own inside this one, so no backup ever replaces another. Null keeps no copy.
    /// </summary>
    public string? BackupDirectory { get; init; } = DefaultBackupDirectory();

    /// <summary>Decoded bytes a texture's rows may cost to read (as when opening).</summary>
    public long MaxDecodedBytes { get; init; } = 1L << 30;

    /// <summary>
    /// Test seam: moves where a cell is painted while the proof still checks the
    /// cell the plan named, so the proof can be shown to catch a wrong rect.
    /// </summary>
    internal Func<SKRectI, SKRectI>? PaintAt { get; init; }

    /// <summary>
    /// Test seam: keys out these pixels too when a checkerboard is cleaned, so
    /// the cleanup's proof can be shown to catch a pixel that was not checker.
    /// </summary>
    internal Func<int, int, bool>? KeyAlso { get; init; }

    /// <summary>Lightbox's own application data, outside every game project.</summary>
    public static string DefaultBackupDirectory() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Lightbox", "write-back");
}

/// <summary>What happens to one sprite.</summary>
public enum GameWriteBackStatus
{
    /// <summary>Drawn, fresh and inside its cell: it will be written.</summary>
    Ready,

    /// <summary>Nothing drawn for it yet; the game keeps what it has.</summary>
    NotDrawn,

    /// <summary>Not written, and says why: a blank key, a sprite that was missing, a texture opened inexactly.</summary>
    Skipped,

    /// <summary>Ink past the cell. Stops the write unless the artist chooses to clip.</summary>
    Overflow,

    /// <summary>Shown more than once with different drawings; one cell holds one. Stops the write.</summary>
    Conflict,

    /// <summary>The game file or its slicing changed since the clip was opened. Stops the write.</summary>
    Stale,
}

/// <summary>One sprite the clip shows, and what write-back will do to it.</summary>
/// <param name="Cell">The cell in the texture, top-left pixels.</param>
/// <param name="Frames">The timeline frames it shows on, each the start of an exposure.</param>
/// <param name="SharedWith">Other clips that show this sprite too — they change with it.</param>
/// <param name="Pixels">The new cell, unpremultiplied RGBA rows, when <see cref="Status"/> is Ready.</param>
/// <param name="Overflow">Pixels of ink past the cell on each side: left, top, right, bottom.</param>
/// <param name="Current">The cell as the game file holds it now, unpremultiplied RGBA rows, when it could be read.</param>
/// <param name="Drawn">
/// What the artist drew for the cell, unpremultiplied RGBA rows, whatever the
/// status — for pictures only. A blocked cell's preview has to show the redraw
/// that blocks it; <see cref="Pixels"/> stays the one thing ever written.
/// </param>
/// <param name="Pivot">The sprite's pivot, normalised as Unity stores it (y up from the cell's bottom), when known.</param>
/// <param name="Added">
/// A new sprite a grown sheet gains for a drawing that had none (Q315): its
/// <see cref="Cell"/> is in the texture as it will be after growing, and
/// <see cref="Sprite"/> is the id the <c>.meta</c> will give it.
/// </param>
public sealed record GameWriteBackCell(
    string Name,
    long Sprite,
    string? TexturePath,
    SKRectI Cell,
    IReadOnlyList<int> Frames,
    GameWriteBackStatus Status,
    string? Reason,
    IReadOnlyList<string> SharedWith,
    byte[]? Pixels,
    (int Left, int Top, int Right, int Bottom) Overflow,
    byte[]? Current = null,
    byte[]? Drawn = null,
    double[]? Pivot = null,
    bool Added = false,
    string? DrawingId = null)
{
    /// <summary>True for a status that stops the whole write.</summary>
    public bool Blocks => Status is GameWriteBackStatus.Stale or GameWriteBackStatus.Conflict or GameWriteBackStatus.Overflow;
}

/// <summary>What happens to the clip's timing (Q311).</summary>
public enum GameTimingStatus
{
    /// <summary>The drawing layer's holds and order are the clip's; the <c>.anim</c> is not written.</summary>
    Unchanged,

    /// <summary>Changed here, not in Unity: the clip's sprite keys will be written.</summary>
    Ready,

    /// <summary>Changed here, but this clip's timing cannot be written yet, and the reason says why. Does not stop the cells.</summary>
    NotWritten,

    /// <summary>Changed here and, differently, in Unity since the clip was opened. Stops the write.</summary>
    Stale,
}

/// <summary>One exposure of the clip: the sprite shown, from which frame, for how long.</summary>
/// <param name="Start">The first timeline frame, from 0.</param>
/// <param name="Sprite">The sprite's name; null for a blank key.</param>
public sealed record GameTimingExposure(int Start, int Length, string? Sprite);

/// <summary>What write-back will do to the clip's timing, and why.</summary>
/// <param name="Clip">The clip, relative to the project.</param>
/// <param name="Changes">One sentence per difference between the game's timing and the drawing layer's.</param>
/// <param name="Before">The clip's timing as the game file holds it now.</param>
/// <param name="After">The timing the drawing layer gives it; equal to <paramref name="Before"/> when unchanged.</param>
public sealed record GameTimingChange(
    GameTimingStatus Status,
    string? Reason,
    string? Clip,
    IReadOnlyList<string> Changes,
    IReadOnlyList<GameTimingExposure> Before,
    IReadOnlyList<GameTimingExposure> After)
{
    internal static readonly GameTimingChange None = new(GameTimingStatus.Unchanged, null, null, [], [], []);

    /// <summary>True for a status that stops the whole write.</summary>
    public bool Blocks => Status == GameTimingStatus.Stale;

    /// <summary>
    /// Animation events, in seconds, that the rewrite would leave past the
    /// clip's new end: Unity keeps them and they never fire. Empty unless
    /// <see cref="Status"/> is Ready.
    /// </summary>
    public IReadOnlyList<double> EventsPastEnd { get; init; } = [];
}

/// <summary>
/// Everything a write-back would do, worked out without writing anything —
/// what the dialog shows and what <c>preview_write_back</c> returns.
/// </summary>
public sealed class GameWriteBackPlan
{
    internal GameWriteBackPlan(string root, string? refused, IReadOnlyList<GameWriteBackCell> cells, IReadOnlyList<string> notes,
        IReadOnlyDictionary<(string Texture, long Sprite), string> expected,
        IReadOnlyDictionary<string, GameWriteBackBackground>? backgrounds = null,
        IReadOnlyDictionary<string, IReadOnlyList<SKRectI>>? slices = null,
        GameTimingChange? timing = null, GameClipEdit? clipEdit = null)
    {
        Slices = slices ?? new Dictionary<string, IReadOnlyList<SKRectI>>(StringComparer.OrdinalIgnoreCase);
        Backgrounds = backgrounds ?? new Dictionary<string, GameWriteBackBackground>(StringComparer.OrdinalIgnoreCase);
        Timing = timing ?? GameTimingChange.None;
        ClipEdit = clipEdit;
        Root = root;
        Refused = refused;
        Cells = cells;
        Notes = notes;
        Expected = expected;
    }

    /// <summary>The game project's folder.</summary>
    public string Root { get; }

    /// <summary>Why nothing at all can be written, or null.</summary>
    public string? Refused { get; }

    /// <summary>Every sprite the drawn track shows, once each.</summary>
    public IReadOnlyList<GameWriteBackCell> Cells { get; }

    /// <summary>Anything else worth saying.</summary>
    public IReadOnlyList<string> Notes { get; }

    /// <summary>Every sprite's rect on each texture, top-left pixels, as the plan saw the slicing; the background is read outside them.</summary>
    internal IReadOnlyDictionary<string, IReadOnlyList<SKRectI>> Slices { get; }

    /// <summary>The hash each Ready cell must still have on disk when it is written.</summary>
    internal IReadOnlyDictionary<(string Texture, long Sprite), string> Expected { get; }

    /// <summary>What happens to the clip's timing.</summary>
    public GameTimingChange Timing { get; }

    /// <summary>The <c>.anim</c> rewrite, when <see cref="Timing"/> is Ready.</summary>
    internal GameClipEdit? ClipEdit { get; }

    /// <summary>A grown sheet's write (Q315), on a document made by <i>New game clip</i>; null on every other.</summary>
    internal GameSheetGrowth? Growth { get; init; }

    /// <summary>
    /// Textures with no real transparency, by path, and the colour each Ready
    /// cell's redraw is laid on (Q312). Empty for a sheet whose alpha means
    /// something: those are written exactly as drawn.
    /// </summary>
    public IReadOnlyDictionary<string, GameWriteBackBackground> Backgrounds { get; }

    /// <summary>
    /// Textures refused because they have no real transparency and their edge is
    /// not one colour, most often a painted checkerboard, which
    /// <see cref="GameLinkWriteBack.PlanCleanup"/> can make really transparent (Q314).
    /// </summary>
    public IReadOnlyList<string> MixedBackground { get; init; } = [];

    /// <summary>The cells that stop the write, each with its reason.</summary>
    public IEnumerable<GameWriteBackCell> Blockers => Cells.Where(c => c.Blocks);

    /// <summary>True when there is something to write and nothing stops it.</summary>
    public bool CanWrite => Refused is null && !Blockers.Any() && !Timing.Blocks
        && (Cells.Any(c => c.Status == GameWriteBackStatus.Ready) || Timing.Status == GameTimingStatus.Ready);
}

/// <summary>
/// The colour a sheet with no real transparency shows around its sprites, read
/// off its corners — what a redraw on that sheet is laid on (Q312).
/// </summary>
/// <param name="AlphaChannel">
/// True for an RGBA file whose every pixel is opaque; false for an RGB file,
/// which is written back as RGB.
/// </param>
public sealed record GameWriteBackBackground(byte R, byte G, byte B, bool AlphaChannel)
{
    /// <summary>The colour as <c>#rrggbb</c>.</summary>
    public string Hex => $"#{R:x2}{G:x2}{B:x2}";
}

/// <summary>What a write-back wrote.</summary>
/// <param name="Textures">Each texture rewritten, relative to the project.</param>
/// <param name="Backups">Where each original was copied, full paths; empty with no backup folder.</param>
/// <param name="Written">The cells written.</param>
/// <param name="Clip">The clip whose timing was rewritten, relative to the project; null when its timing was not written.</param>
public sealed record GameWriteBackResult(
    IReadOnlyList<string> Textures,
    IReadOnlyList<string> Backups,
    IReadOnlyList<GameWriteBackCell> Written,
    string? Clip = null);

/// <summary>
/// The planned <c>.anim</c> rewrite: the bytes it must still have, the text to
/// write, and the exposures the record takes on once it lands.
/// </summary>
/// <param name="Frames">Per key, the drawing shown and where: the record's exposures once it lands.</param>
internal sealed record GameClipEdit(string Path, string Hash, string Text, IReadOnlyList<Lightbox.Import.Unity.UnityExposure> Exposures,
    IReadOnlyList<(string Drawing, int Start, int Length)> Frames);

/// <summary>
/// A write-back that stopped. Nothing in the game project was changed unless
/// <see cref="Replaced"/> names textures: replacing several is one rename each,
/// and a later rename can be refused after an earlier one landed. The document's
/// record matches every texture named there.
/// </summary>
public class GameWriteBackException(string message, Exception? inner = null) : Exception(message, inner)
{
    /// <summary>Textures already replaced when it stopped, relative to the project; empty almost always.</summary>
    public IReadOnlyList<string> Replaced { get; init; } = [];
}

/// <summary>
/// Writes a document's drawings back over the sprites it was opened from —
/// step 3 of docs/DESIGN-unity-link.md.
/// </summary>
public static partial class GameLinkWriteBack
{
    /// <summary>
    /// Why <paramref name="root"/> cannot be the project <paramref name="doc"/>'s
    /// clip came from, or null — asked by the dialog and by preview_write_back
    /// before any scan.
    /// </summary>
    /// <param name="agent">Worded for an agent, which cannot choose the folder, rather than for the dialog, where the artist does.</param>
    internal static string? FolderProblem(string root, Doc doc, bool agent = false)
    {
        var choose = agent ? "The artist links the one" : "Choose the one";
        if (doc.GameSource is not { } source) return "This document was not opened from a game clip.";
        var clip = Path.GetFileName(source.Clip);
        if (root.Length == 0) return $"{(agent ? "The artist links" : "Choose")} the Unity project {clip} was opened from.";
        if (GameFolder.Problem(root) is { } refused) return refused;   // before any look at the folder (Q303)
        if (!Directory.Exists(root) || !UnityProjectScanner.LooksLikeUnityProject(root))
            return $"That folder is not a Unity project. {choose} {clip} was opened from.";
        if (UnityProjectScanner.Inside(root, source.Clip) is not { } full || !File.Exists(full))
            return $"That project has no {source.Clip}. {choose} {clip} was opened from.";
        return null;
    }

    /// <summary>
    /// Works out what a write-back would do, reading the game project and
    /// writing nothing. <paramref name="index"/> must be a scan of the project
    /// the document was opened from, made now: every cell is checked against
    /// the slicing as it is today.
    /// </summary>
    public static GameWriteBackPlan Plan(Doc doc, UnityProjectIndex index, GameWriteBackOptions? options = null) =>
        PlanChecked(doc, index, options ?? new GameWriteBackOptions());

    /// <summary>
    /// Writes a plan's Ready cells, and on success updates the document's record
    /// so the next write-back is checked against what was written.
    /// </summary>
    /// <exception cref="GameWriteBackException">It stopped; no game file was changed unless its <see cref="GameWriteBackException.Replaced"/> says so.</exception>
    public static GameWriteBackResult Write(Doc doc, GameWriteBackPlan plan, GameWriteBackOptions? options = null) =>
        WriteChecked(doc, plan, options ?? new GameWriteBackOptions());
}
