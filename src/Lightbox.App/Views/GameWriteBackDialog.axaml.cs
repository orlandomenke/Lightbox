using System.Collections.ObjectModel;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Lightbox.App.Rendering;
using Lightbox.App.Services;
using Lightbox.Core.Documents;
using Lightbox.Import.Unity;
using SkiaSharp;

namespace Lightbox.App.Views;

/// <summary>One sprite in the write-back dialog: what the game has, what it will have, and why.</summary>
public sealed class GameWriteBackRow
{
    public required string Name { get; init; }
    public required string Frames { get; init; }
    public required string Status { get; init; }
    public string? Reason { get; init; }
    public string? Shared { get; init; }
    public Bitmap? Now { get; init; }
    public Bitmap? After { get; init; }

    internal int Width { get; init; }
    internal int Height { get; init; }
    internal byte[]? NowBytes { get; init; }
    internal byte[]? AfterBytes { get; init; }

    /// <summary>A fresh copy of the game's cell, unpremultiplied; the caller disposes it.</summary>
    internal SKBitmap? NowPixels => GameWriteBackDialog.Cell(NowBytes, Width, Height);

    /// <summary>A fresh copy of the cell as it will be written; the caller disposes it.</summary>
    internal SKBitmap? AfterPixels => GameWriteBackDialog.Cell(AfterBytes, Width, Height);
}

/// <summary>One sheet the write touches, scaled to fit, with its touched cells outlined.</summary>
public sealed class GameWriteBackSheet
{
    public required string Texture { get; init; }
    public Bitmap? Image { get; init; }
    internal int Width { get; init; }
    internal int Height { get; init; }
    internal byte[] Bytes { get; init; } = [];

    /// <summary>A fresh copy of the picture, unpremultiplied; the caller disposes it.</summary>
    internal SKBitmap Pixels => GameWriteBackDialog.Cell(Bytes, Width, Height)!;
}

/// <summary>
/// <c>File ▸ Write back to game…</c> — the human half of the visual check
/// (step 4 of docs/DESIGN-unity-link.md, Q300).
/// </summary>
/// <remarks>
/// <para>
/// <b>Nothing is written until the button is pressed.</b> Opening the window,
/// choosing the folder and ticking the clip box all only preview
/// (<see cref="GameLinkWriteBack.Plan"/>); the one button writes what the
/// preview showed, and the write proves itself before it replaces anything.
/// </para>
/// <para>
/// <b>Per sprite, two pictures:</b> the cell as the game file holds it now, and
/// the cell as it will be after. The design asked for a third — the game cell
/// after the write — and that one is the second by construction: the write
/// refuses unless the file it produced decodes to exactly these pixels, so
/// showing it twice would be showing the same picture under two captions.
/// </para>
/// <para>
/// <b>Each sheet the write touches</b>, with the cells it changes outlined: on an
/// atlas a dozen clips share, the picture that says "only these". It is sampled
/// a row at a time, so a 12 288-pixel sheet costs one row of memory to show.
/// </para>
/// <para>
/// <b>Whatever stops the write is said first</b>, in a warning above the list,
/// so a greyed button always has its reason on screen.
/// </para>
/// </remarks>
public partial class GameWriteBackDialog : Window
{
    /// <summary>
    /// The colour the touched cells are outlined in on a sheet: the overlay
    /// accent, since an outline over art is chrome (DESIGN.md, On the canvas).
    /// </summary>
    public static readonly SKColor Outline = Rendering.OverlayStyle.Accent;

    /// <summary>The largest a sheet is shown, either side.</summary>
    private const int SheetWidth = 580, SheetHeight = 220;

    /// <summary>The folder chosen last, this session, for a document that names none.</summary>
    private static string? _lastRoot;

    private readonly Doc? _doc;
    private readonly Action? _written;
    private GameWriteBackPlan? _plan;
    private int _generation;
    private string? _lastWrite;
    private string? _previewedRoot;
    private bool _writing;

    public ObservableCollection<GameWriteBackRow> Rows { get; } = [];
    public ObservableCollection<GameWriteBackSheet> Sheets { get; } = [];

    /// <summary>Where originals are copied; by default Lightbox's own folder, outside every project.</summary>
    public string? BackupDirectory { get; init; } = GameWriteBackOptions.DefaultBackupDirectory();

    /// <summary>The application's link to an open Unity Editor: Unity's CLI on this machine, if any (Q321).</summary>
    internal static IUnityEditorLink DefaultEditorLink => UnityCliEditorLink.Shared;

    /// <summary>
    /// Told after anything is written, so the Unity Editor open on the game picks
    /// it up at once. With no Editor it says nothing and the dialog shows nothing.
    /// </summary>
    public IUnityEditorLink? EditorLink { get; init; } = DefaultEditorLink;

    /// <summary>The designer's constructor; the application always uses the other one.</summary>
    public GameWriteBackDialog()
    {
        InitializeComponent();
        DataContext = this;
    }

    /// <param name="gameRoot">The game project's folder when it is known; otherwise the last one chosen.</param>
    /// <param name="written">Called after anything was written, so the document's changed record gets saved.</param>
    public GameWriteBackDialog(Doc doc, string? gameRoot, Action written) : this()
    {
        _doc = doc;
        _written = written;
        RootBox.Text = gameRoot ?? _lastRoot;
        Opened += async (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(RootBox.Text)) await Preview();
            else StatusText.Text = $"Choose the Unity project {Path.GetFileName(doc.GameSource?.Clip ?? "this clip")} was opened from.";
        };
    }

    // ---- preview -------------------------------------------------------------------

    /// <summary>Works out the write again from the folder and the clip box, and shows it.</summary>
    internal async Task Preview()
    {
        if (_doc is null || _writing) return;
        var generation = ++_generation;
        ShowCleanup(null);   // a cleanup previewed against the last plan is withdrawn until this one lands
        var root = RootBox.Text?.Trim() ?? "";
        _previewedRoot = root;
        WriteButton.IsEnabled = false;

        if (FolderProblem(root, _doc) is { } problem)
        {
            Show(generation, null, [], problem);
            return;
        }
        _lastRoot = root;
        var options = Options();
        StatusText.Text = "Checking the game project…";
        try
        {
            var (plan, sheets) = await Task.Run(() =>
            {
                var p = GameLinkWriteBack.Plan(_doc, UnityProjectScanner.Scan(root), options);
                return (p, SheetsFor(p));
            });
            Show(generation, plan, sheets, null);
        }
        // The list Save's write-back catches: now that Save opens this window, a
        // malformed game file must not throw out of the async Opened handler.
        catch (Exception e) when (GameSaveWriteBack.Unreadable(e))
        {
            Show(generation, null, [], $"The game project could not be read: {e.Message}");
        }
    }

    private GameWriteBackOptions Options() => new()
    {
        ClipOverflow = ClipBox.IsChecked == true,
        BackupDirectory = BackupDirectory,
    };

    private static string? FolderProblem(string root, Doc doc) => GameLinkWriteBack.FolderProblem(root, doc);

    private void Show(int generation, GameWriteBackPlan? plan, List<GameWriteBackSheet> sheets, string? problem)
    {
        if (generation != _generation) return;   // a newer preview is on its way
        _plan = plan;
        Rows.Clear();
        Sheets.Clear();

        var blockers = (plan?.Blockers.Select(b => $"{b.Name}: {b.Reason}") ?? [])
            .Concat(plan?.Timing is { Blocks: true } t ? [$"{Path.GetFileName(t.Clip)}: {t.Reason}"] : []).ToList();
        var notice = problem ?? plan?.Refused ?? (blockers.Count == 0 ? null : string.Join("\n",
            blockers.Take(4).Append(blockers.Count > 4 ? $"…and {blockers.Count - 4} more." : null).OfType<string>()));
        PlanNotice.IsVisible = notice is not null;
        PlanNoticeText.Text = notice is null ? null
            : (problem is null && plan?.Refused is null ? "Nothing will be written while these stand:\n" : "") + notice;

        if (plan is not null)
        {
            foreach (var c in plan.Cells) Rows.Add(Row(c));
            foreach (var s in sheets) Sheets.Add(s);
        }
        var timing = plan is null || problem is not null || plan.Refused is not null ? null : TimingSaid(plan.Timing);
        TimingPanel.IsVisible = timing is not null;
        TimingText.Text = timing;
        ClipRow.IsVisible = ClipBox.IsChecked == true || (plan?.Cells.Any(c => c.Status == GameWriteBackStatus.Overflow) ?? false);
        WriteButton.IsEnabled = plan?.CanWrite ?? false;
        ShowCleanup(plan);
        StatusText.Text = string.Join(" ", new[] { _lastWrite, plan is null ? null : Summary(plan) }.OfType<string>());
    }

    /// <summary>
    /// What the clip's timing will do, or null when it is the game's: the
    /// changes when it will be written, the reason when it will not.
    /// </summary>
    private static string? TimingSaid(GameTimingChange t)
    {
        var clip = Path.GetFileName(t.Clip ?? "the clip");
        var changes = string.Join("\n", t.Changes.Take(8).Select(c => "• " + char.ToUpperInvariant(c[0]) + c[1..] + ".")
            .Append(t.Changes.Count > 8 ? $"…and {t.Changes.Count - 8} more." : null).OfType<string>());
        return t.Status switch
        {
            GameTimingStatus.Ready => $"Timing: {clip} will be rewritten to the drawing layer's holds and order.\n{changes}",
            GameTimingStatus.NotWritten => $"Timing: {clip} is left as it is: {t.Reason}.",
            GameTimingStatus.Stale => $"Timing: {clip} — {t.Reason}." + (changes.Length > 0 ? $"\n{changes}" : ""),
            _ => null,
        };
    }

    private static string Summary(GameWriteBackPlan plan)
    {
        var ready = plan.Cells.Where(c => c.Status == GameWriteBackStatus.Ready).ToList();
        var undrawn = plan.Cells.Count(c => c.Status == GameWriteBackStatus.NotDrawn);
        var parts = new List<string>();
        var added = ready.Count(c => c.Added);
        if (added > 0)
            parts.Add($"{Count(added, "new sprite")} will be added to {string.Join(", ", ready.Where(c => c.Added).Select(c => c.TexturePath).Distinct())}; "
                + "no sprite already in it moves.");
        if (ready.Count > added)
            parts.Add($"{Count(ready.Count - added, "sprite")} will be written into {string.Join(", ", ready.Where(c => !c.Added).Select(c => c.TexturePath).Distinct())}.");
        else if (plan.Refused is null && plan.Timing.Status != GameTimingStatus.Ready) parts.Add("Nothing is ready to write yet.");
        if (plan.Timing.Status == GameTimingStatus.Ready) parts.Add($"The timing will be written into {plan.Timing.Clip}.");
        if (undrawn > 0) parts.Add($"{Count(undrawn, "sprite")} not drawn yet {(undrawn == 1 ? "keeps its" : "keep their")} game picture.");
        parts.AddRange(plan.Notes.Select(n => char.ToUpperInvariant(n[0]) + n[1..] + "."));
        return string.Join(" ", parts);
    }

    private static string Count(int n, string noun) => n == 1 ? $"1 {noun}" : $"{n} {noun}s";

    private static GameWriteBackRow Row(GameWriteBackCell c)
    {
        var w = c.Cell.Width;
        var h = c.Cell.Height;
        var after = c.Status == GameWriteBackStatus.Ready ? c.Pixels : c.Current;
        return new GameWriteBackRow
        {
            Name = c.Name,
            Frames = c.Frames.Count == 1 ? $"Frame {c.Frames[0] + 1}" : $"Frames {string.Join(", ", c.Frames.Select(f => f + 1))}",
            Status = c.Status switch
            {
                GameWriteBackStatus.Ready when c.Added => "New sprite",
                GameWriteBackStatus.Ready => "Will be written",
                GameWriteBackStatus.NotDrawn => "Not drawn yet",
                GameWriteBackStatus.Skipped => "Not written",
                GameWriteBackStatus.Overflow => "Ink past its cell",
                GameWriteBackStatus.Conflict => "Two different drawings",
                _ => "Changed in the game",
            },
            Reason = c.Status is GameWriteBackStatus.NotDrawn ? null : c.Reason,
            Shared = c.SharedWith.Count == 0 ? null
                : $"Also shown by {string.Join(", ", c.SharedWith.Select(Path.GetFileNameWithoutExtension))}, which will change with it.",
            Width = w,
            Height = h,
            NowBytes = c.Current,
            AfterBytes = after,
            Now = Thumbnail(c.Current, w, h),
            After = Thumbnail(after, w, h),
        };
    }

    // ---- pictures ------------------------------------------------------------------

    /// <summary>Unpremultiplied RGBA rows as a bitmap, or null when there are none.</summary>
    internal static SKBitmap? Cell(byte[]? rgba, int w, int h)
    {
        if (rgba is null || w <= 0 || h <= 0 || rgba.Length < w * h * 4) return null;
        var bmp = new SKBitmap(new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        System.Runtime.InteropServices.Marshal.Copy(rgba, 0, bmp.GetPixels(), w * h * 4);
        return bmp;
    }

    private static Bitmap? Thumbnail(byte[]? rgba, int w, int h)
    {
        using var cell = Cell(rgba, w, h);
        return cell is null ? null : ThumbnailRenderer.RenderChecker(cell, 64, 64);
    }

    /// <summary>
    /// Each texture with a cell to write, scaled down to fit (never up) by
    /// sampling — read a row at a time, so a huge atlas costs one row — with
    /// the cells to be written outlined.
    /// </summary>
    private static List<GameWriteBackSheet> SheetsFor(GameWriteBackPlan plan)
    {
        var sheets = new List<GameWriteBackSheet>();
        foreach (var group in plan.Cells.Where(c => c.Status == GameWriteBackStatus.Ready)
                     .GroupBy(c => c.TexturePath!, StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var full = UnityProjectScanner.Inside(plan.Root, group.Key);
                if (full is null || UnityProjectScanner.IsLink(full)) continue;
                using var stream = File.OpenRead(full);
                using var rows = PngRows.Open(stream, group.Key);
                var (picture, w, h, scale) = Sample(rows);
                // A new sprite's cell is in the sheet as it will be after growing, not this one.
                foreach (var c in group.Where(c => !c.Added)) Outlined(picture, w, h, c.Cell, scale);
                using var bmp = Cell(picture, w, h)!;
                sheets.Add(new GameWriteBackSheet
                {
                    Texture = group.Key,
                    Width = w,
                    Height = h,
                    Bytes = picture,
                    Image = ThumbnailRenderer.RenderChecker(bmp, w, h),
                });
            }
            catch (Exception e) when (e is FormatException or IOException or UnauthorizedAccessException)
            {
                // The sheet is a picture; the write's own checks decide everything.
            }
        }
        return sheets;
    }

    /// <summary>
    /// A sheet scaled down to fit (never up) by sampling, read a row at a time so
    /// a huge atlas costs one row. Pixels <paramref name="clear"/> names come out
    /// transparent: the sheet as a cleanup would leave it.
    /// </summary>
    internal static (byte[] Picture, int W, int H, double Scale) Sample(PngRows rows, Func<int, int, bool>? clear = null)
    {
        var scale = Math.Min(1.0, Math.Min((double)SheetWidth / rows.Width, (double)SheetHeight / rows.Height));
        var w = Math.Max(1, (int)(rows.Width * scale));
        var h = Math.Max(1, (int)(rows.Height * scale));
        var picture = new byte[w * h * 4];
        var row = new byte[rows.Width * 4];
        var next = 0;   // the next picture row to fill
        for (var y = 0; y < rows.Height && next < h; y++)
        {
            rows.ReadRow(row);
            while (next < h && (int)(next / scale) == y)
            {
                for (var x = 0; x < w; x++)
                {
                    var sx = Math.Min(rows.Width - 1, (int)(x / scale));
                    if (clear?.Invoke(sx, y) != true)
                        Buffer.BlockCopy(row, sx * 4, picture, (next * w + x) * 4, 4);
                }
                next++;
            }
        }
        return (picture, w, h, scale);
    }

    private static void Outlined(byte[] picture, int w, int h, SKRectI cell, double scale)
    {
        var l = Math.Clamp((int)(cell.Left * scale), 0, w - 1);
        var t = Math.Clamp((int)(cell.Top * scale), 0, h - 1);
        var r = Math.Clamp((int)Math.Ceiling(cell.Right * scale) - 1, l, w - 1);
        var b = Math.Clamp((int)Math.Ceiling(cell.Bottom * scale) - 1, t, h - 1);
        void Set(int x, int y)
        {
            var i = (y * w + x) * 4;
            picture[i] = Outline.Red;
            picture[i + 1] = Outline.Green;
            picture[i + 2] = Outline.Blue;
            picture[i + 3] = Outline.Alpha;
        }
        for (var x = l; x <= r; x++) { Set(x, t); Set(x, b); }
        for (var y = t; y <= b; y++) { Set(l, y); Set(r, y); }
    }

    // ---- writing -------------------------------------------------------------------

    /// <summary>Writes what the preview showed, says what happened, and previews again.</summary>
    internal async Task WriteBack()
    {
        if (_doc is null || _writing || _plan is not { CanWrite: true } plan) return;
        // While the write runs nothing may start a preview: one that landed
        // first would re-enable the button on a plan taken mid-write.
        _writing = true;
        ++_generation;   // and none already in flight may land over the result
        SetBusy(true);
        StatusText.Text = "Writing…";
        var options = Options();
        var wrote = false;
        try
        {
            try
            {
                var result = await Task.Run(() => GameLinkWriteBack.Write(_doc, plan, options));
                var names = string.Join(", ", result.Written.Where(c => !c.Added).Select(c => c.Name));
                var added = string.Join(", ", result.Written.Where(c => c.Added).Select(c => c.Name));
                _lastWrite = string.Join(" ", new[]
                    {
                        names.Length == 0 ? null : $"Wrote {names} into {string.Join(", ", result.Textures)}.",
                        added.Length == 0 ? null : $"Added {added} to {string.Join(", ", result.Written.Where(c => c.Added).Select(c => c.TexturePath).Distinct())}.",
                        result.Clip is null ? null : $"Wrote the timing into {result.Clip}.",
                    }.OfType<string>())
                    + (result.Backups.Count == 0 ? "" : $" The original{(result.Backups.Count == 1 ? " is" : "s are")} copied to {Path.GetDirectoryName(result.Backups[0])}.");
                _written?.Invoke();
                wrote = true;
            }
            catch (GameWriteBackException e)
            {
                _lastWrite = e.Message.Length > 0 ? char.ToUpperInvariant(e.Message[0]) + e.Message[1..] : "The write-back stopped.";
                if (e.Replaced.Count > 0)
                {
                    _written?.Invoke();
                    wrote = true;   // some files did change, and Unity should see them
                }
            }
            // The refresh follows the write (Q321), still busy, so the preview
            // that follows reads whatever Unity's importer left. What was
            // written is said first, so it never waits on Unity.
            StatusText.Text = _lastWrite;
            if (wrote && (await EditorLink.AfterWrite(plan.Root)).Said is { } unity) _lastWrite += " " + unity;
        }
        finally
        {
            _writing = false;
            SetBusy(false);
        }
        await Preview();
    }

    private void SetBusy(bool busy)
    {
        WriteButton.IsEnabled = false;
        CloseButton.IsEnabled = !busy;
        RootBox.IsEnabled = !busy;
        BrowseButton.IsEnabled = !busy;
        ClipBox.IsEnabled = !busy;
        CleanupButton.IsEnabled = !busy;
        CleanupConfirm.IsEnabled = !busy;
    }

    // ---- events --------------------------------------------------------------------

    /// <summary>
    /// A folder being typed withdraws the preview at once: the plan on screen
    /// belongs to the old folder, and Enter must not be able to write it.
    /// </summary>
    private void OnRootTyped(object? sender, TextChangedEventArgs e)
    {
        if (_doc is null || (RootBox.Text?.Trim() ?? "") == _previewedRoot) return;
        ++_generation;
        _plan = null;
        WriteButton.IsEnabled = false;
        ShowCleanup(null);
    }

    /// <summary>Enter in the folder box checks the folder; it never presses Write back.</summary>
    private async void OnRootKeyDown(object? sender, Avalonia.Input.KeyEventArgs e)
    {
        if (e.Key != Avalonia.Input.Key.Enter) return;
        e.Handled = true;
        await Preview();
    }

    private async void OnRootCommitted(object? sender, RoutedEventArgs e)
    {
        if ((RootBox.Text?.Trim() ?? "") != _previewedRoot) await Preview();
    }

    private async void OnBrowse(object? sender, RoutedEventArgs e)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "The Unity project this clip came from",
            AllowMultiple = false,
        });
        if (folders.Count == 0 || folders[0].TryGetLocalPath() is not { } dir) return;
        RootBox.Text = dir;
        await Preview();
    }

    private async void OnClipChanged(object? sender, RoutedEventArgs e)
    {
        if (_doc is not null && _plan is not null) await Preview();
    }

    private async void OnWrite(object? sender, RoutedEventArgs e) => await WriteBack();

    private void OnClose(object? sender, RoutedEventArgs e) => Close();
}
