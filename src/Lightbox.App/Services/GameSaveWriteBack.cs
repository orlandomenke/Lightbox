using Lightbox.Core.Documents;
using Lightbox.Import.Unity;

namespace Lightbox.App.Services;

/// <summary>What saving did to the game.</summary>
public enum GameSaveOutcome
{
    /// <summary>The document was not opened from a game clip.</summary>
    NotFromAGame,

    /// <summary>Nothing to write and nothing in the way.</summary>
    Nothing,

    /// <summary>Written without asking.</summary>
    Written,

    /// <summary>
    /// Something the write-back window can resolve needs the artist: ink past
    /// a cell, a sprite another clip shows, a checkerboard sheet, an event the
    /// new timing would strand. The window opens; nothing was written.
    /// </summary>
    NeedsTheArtist,

    /// <summary>
    /// Refused for a reason the window cannot fix (no linked game, a sprite or
    /// the timing changed in Unity, a whole-plan refusal): said in the status
    /// line only, so a stale clip does not cost a dialog on every save.
    /// </summary>
    NotWritten,

    /// <summary>The write stopped part-way; the message says what, if anything, landed.</summary>
    Failed,
}

/// <summary>
/// What saving a document opened from a game clip did to the game (Q320), and
/// the sentence the artist is told.
/// </summary>
/// <remarks>
/// <para>
/// <b>Save writes back when nothing needs a decision.</b> Both kinds of "not
/// now" are read off the same plan the write-back window shows, so the two
/// cannot disagree. What only linking the game or reopening the clip can fix is
/// <see cref="GameSaveOutcome.NotWritten"/>, said in the status line. What the
/// window can resolve, or what would change the game in a way the artist did
/// not draw, is <see cref="GameSaveOutcome.NeedsTheArtist"/>, and the window
/// opens. Nothing is written in either case.
/// </para>
/// <para>
/// What is written without asking still says everything the window would have
/// shown beside it: a timing that could not be written yet, sprites skipped,
/// the plan's notes (rounded keys, a background colour laid under the redraw),
/// and where the originals were copied.
/// </para>
/// <para>
/// Only the artist's own save calls this. Autosave, recovery and anything an
/// agent can reach never write the game.
/// </para>
/// </remarks>
public sealed record GameSaveWriteBack(GameSaveOutcome Outcome, string? Said, GameWriteBackResult? Result = null)
{
    /// <summary>
    /// Plans the write-back of <paramref name="doc"/> into <paramref name="root"/>
    /// and writes it when nothing needs the artist. Never throws for anything
    /// the game project can do.
    /// </summary>
    public static GameSaveWriteBack Run(Doc doc, string? root, GameWriteBackOptions options)
    {
        if (doc.GameSource is null) return new(GameSaveOutcome.NotFromAGame, null);
        var clip = Path.GetFileNameWithoutExtension(doc.GameSource.Clip);
        if (string.IsNullOrWhiteSpace(root))
            return new(GameSaveOutcome.NotWritten, $"{clip} was not written back: no game is linked on this computer; link it in the Game clips docker.");

        GameWriteBackPlan plan;
        try
        {
            // Inside the try: the clip path comes from the document, and a
            // crafted one makes path handling throw.
            if (GameLinkWriteBack.FolderProblem(root, doc) is { } problem)
                return new(GameSaveOutcome.NotWritten, $"{clip} was not written back: {problem.TrimEnd('.')}.");
            plan = GameLinkWriteBack.Plan(doc, UnityProjectScanner.Scan(root), options);
        }
        catch (Exception e) when (Unreadable(e))
        {
            return new(GameSaveOutcome.NotWritten, $"{clip} was not written back: the game project could not be read: {e.Message.TrimEnd('.')}.");
        }

        if (CannotWrite(plan) is { } stuck)
            return new(GameSaveOutcome.NotWritten, $"{clip} was not written back: {stuck.TrimEnd('.')}.");
        if (NeedsADecision(plan) is { } why)
            return new(GameSaveOutcome.NeedsTheArtist, $"{clip} was not written back yet: {why.TrimEnd('.')}.");
        // Unchanged is untouched: a cell the game already holds exactly is Ready
        // again after every write, and rewriting it on each save would reimport
        // the atlas and leave a backup copy behind every time.
        if (!plan.CanWrite || !Changes(plan)) return new(GameSaveOutcome.Nothing, null);

        try
        {
            var result = GameLinkWriteBack.Write(doc, plan, options);
            return new(GameSaveOutcome.Written, Wrote(clip, result, plan), result);
        }
        catch (GameWriteBackException e)
        {
            var landed = e.Replaced.Count == 0 ? " Nothing in the game was changed." : $" Already replaced: {string.Join(", ", e.Replaced)}.";
            return new(GameSaveOutcome.Failed, $"{clip} was not written back: {e.Message.TrimEnd('.')}.{landed}");
        }
        catch (Exception e) when (Unreadable(e))
        {
            return new(GameSaveOutcome.Failed, $"{clip} was not written back: {e.Message.TrimEnd('.')}.");
        }
    }

    /// <summary>
    /// What a game project's files can make the reader or writer throw: the
    /// list the MCP preview catches, so a malformed file never reaches an
    /// <c>async void</c> save handler and takes the app down.
    /// </summary>
    internal static bool Unreadable(Exception e) => e is IOException or UnauthorizedAccessException or FormatException
        or ArgumentException or GameWriteBackException or System.Text.Json.JsonException or KeyNotFoundException
        or InvalidOperationException or InvalidDataException;

    /// <summary>
    /// Why <paramref name="plan"/> cannot be written in a way the window could
    /// fix (only linking, reopening or redrawing can), or null. Checked first:
    /// opening the window for an overflow is pointless while a stale cell
    /// would still stop the write.
    /// </summary>
    public static string? CannotWrite(GameWriteBackPlan plan)
    {
        if (plan.Refused is { } refused) return refused;
        if (plan.Timing.Blocks) return plan.Timing.Reason ?? "the clip's timing changed in the game too; reopen the clip";
        var stuck = plan.Blockers.FirstOrDefault(c => c.Status != GameWriteBackStatus.Overflow && !OnMixedSheet(plan, c));
        return stuck is null ? null : $"{stuck.Name}: {stuck.Reason}";
    }

    /// <summary>
    /// Why <paramref name="plan"/> needs the artist in the write-back window
    /// before anything is written, or null when save may write it straight away.
    /// </summary>
    public static string? NeedsADecision(GameWriteBackPlan plan)
    {
        if (plan.Blockers.FirstOrDefault() is { } blocked) return $"{blocked.Name}: {blocked.Reason}";
        if (plan.Cells.FirstOrDefault(c => Differs(c) && c.SharedWith.Count > 0) is { } shared)
        {
            var others = string.Join(", ", shared.SharedWith.Select(Path.GetFileNameWithoutExtension));
            return $"{shared.Name} is also shown in {others}, which would change with it.";
        }
        // A gameplay event that silently stops firing is a change nobody drew.
        if (plan.Timing.EventsPastEnd.Count > 0)
            return FormattableString.Invariant($"the new timing ends before the clip's event at {plan.Timing.EventsPastEnd[0]:0.###}s, which would never fire.");
        return null;
    }

    /// <summary>A cell refused because its sheet's painted checkerboard can be cleaned in the window (Q314).</summary>
    private static bool OnMixedSheet(GameWriteBackPlan plan, GameWriteBackCell cell) =>
        cell.TexturePath is { } t && plan.MixedBackground.Contains(t, StringComparer.OrdinalIgnoreCase);
    /// <summary>True when writing <paramref name="plan"/> would change a byte in the game.</summary>
    public static bool Changes(GameWriteBackPlan plan) =>
        plan.Timing.Status == GameTimingStatus.Ready || plan.Cells.Any(Differs);

    /// <summary>A Ready cell whose drawing is not what the game file holds now.</summary>
    private static bool Differs(GameWriteBackCell c) => c.Status == GameWriteBackStatus.Ready
        && (c.Current is null || c.Pixels is null || !c.Pixels.AsSpan().SequenceEqual(c.Current));

    /// <summary>
    /// What was written, and everything the window would have shown beside it:
    /// sprites skipped, the plan's notes, and where the originals went.
    /// </summary>
    private static string Wrote(string clip, GameWriteBackResult result, GameWriteBackPlan plan)
    {
        var parts = new List<string>();
        if (result.Written.Count > 0)
            parts.Add(result.Written.Count <= 3
                ? string.Join(", ", result.Written.Select(c => c.Name))
                : $"{result.Written.Count} sprites");
        if (result.Clip is not null) parts.Add("the timing");
        var said = $"Wrote {string.Join(" and ", parts)} into {clip}.";
        if (plan.Timing.Status == GameTimingStatus.NotWritten && plan.Timing.Reason is { } reason)
            said += $" The timing was not written: {reason}";
        var skipped = plan.Cells.Where(c => c.Status == GameWriteBackStatus.Skipped).Select(c => c.Name).ToList();
        if (skipped.Count > 0) said += $" Not written: {string.Join(", ", skipped)}.";
        foreach (var note in plan.Notes) said += $" {note.TrimEnd('.')}.";
        if (result.Backups.Count > 0 && Path.GetDirectoryName(result.Backups[0]) is { } folder)
            said += $" The originals are in {folder}.";
        return said;
    }
}
