using System.Collections.ObjectModel;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Lightbox.App.Services;
using Lightbox.Core.Timeline;
using Lightbox.Import.Unity;
using SkiaSharp;

namespace Lightbox.App.Views;

/// <summary>
/// <c>File ▸ Slice game sheet…</c> (Q309): Lightbox cuts a sheet of the linked
/// game into sprites and checks its own cut; the artist looks at the picture;
/// only <i>Write slicing</i> puts the rects and pivots into the <c>.meta</c>.
/// </summary>
public partial class GameSheetSliceDialog : Window
{
    private readonly string? _root;
    private GameSheetSlicePlan? _plan;
    private int _generation;
    private string? _lastWrite;
    private bool _writing;

    /// <summary>One line per check, ticked or crossed.</summary>
    public ObservableCollection<string> Checks { get; } = [];

    /// <summary>Where the old <c>.meta</c> is copied; by default Lightbox's own folder, outside every game.</summary>
    public string? BackupDirectory { get; init; } = GameWriteBackOptions.DefaultBackupDirectory();

    /// <summary>Told after the slicing is written, so the open Unity Editor picks it up (Q321).</summary>
    public IUnityEditorLink? EditorLink { get; init; } = GameWriteBackDialog.DefaultEditorLink;

    /// <summary>The designer's constructor; the application always uses the other one.</summary>
    public GameSheetSliceDialog()
    {
        InitializeComponent();
        DataContext = this;
    }

    /// <param name="gameRoot">The linked game's folder, or null when nothing is linked.</param>
    /// <param name="texture">A sheet to open with, inside the game; null to choose one.</param>
    public GameSheetSliceDialog(string? gameRoot, string? texture) : this()
    {
        _root = gameRoot;
        SheetBox.Text = texture;
        Opened += async (_, _) => await Preview();
    }

    // ---- preview -------------------------------------------------------------------

    /// <summary>Slices the named sheet again and shows it. Writes nothing.</summary>
    internal async Task Preview()
    {
        if (_writing) return;
        var generation = ++_generation;
        WriteButton.IsEnabled = false;
        if (_root is null)
        {
            Show(generation, null, null,
                "No game is linked. Link the Unity project in the Game clips docker (Window menu), then slice its sheets here.");
            return;
        }
        var texture = SheetBox.Text?.Trim().Replace('\\', '/') ?? "";
        if (texture.Length == 0)
        {
            Show(generation, null, null, null);
            StatusText.Text = "Choose a sheet in the game with Browse….";
            return;
        }
        StatusText.Text = "Slicing the sheet…";
        var root = _root;
        try
        {
            var (plan, picture) = await Task.Run(() =>
            {
                var p = GameSheetSlice.Plan(root, texture);
                using var bmp = GameSheetSlice.Picture(p);
                return (p, bmp is null ? null : Encode(bmp));
            });
            Show(generation, plan, picture, null);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException or GameWriteBackException or ArgumentException)
        {
            Show(generation, null, null, $"The sheet could not be read: {e.Message}");
        }
    }

    private static byte[] Encode(SKBitmap bmp)
    {
        using var image = SKImage.FromBitmap(bmp);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private void Show(int generation, GameSheetSlicePlan? plan, byte[]? picture, string? problem)
    {
        if (generation != _generation) return;   // a newer preview is on its way
        _plan = plan;
        Checks.Clear();
        var notice = problem ?? plan?.Refused ?? (plan?.Meta is { } meta ? Losses(meta) : null);
        PlanNotice.IsVisible = notice is not null;
        PlanNoticeText.Text = notice;
        PictureImage.Source = picture is null ? null : new Bitmap(new MemoryStream(picture));
        if (plan is not null)
            foreach (var c in plan.Slicing.Checks)
                Checks.Add($"{(c.Passed ? "✓" : "✗")} {Label(c.Check)}: {c.Detail}");
        WriteButton.IsEnabled = plan?.CanWrite ?? false;
        StatusText.Text = string.Join(" ", new[] { _lastWrite, plan is null ? null : Summary(plan) }.OfType<string>());
    }

    /// <summary>
    /// Everything the write takes away, said before the button is pressed:
    /// the confirmation is only worth what it was told.
    /// </summary>
    internal static string? Losses(Lightbox.Import.Unity.UnityMetaSpriteWrite meta)
    {
        var lines = new List<string>();
        if (meta.Removed.Count > 0)
            lines.Add($"{meta.Removed.Count} sprite(s) the sheet has now will be gone: {string.Join(", ", meta.Removed.Take(6))}"
                      + (meta.Removed.Count > 6 ? ", …" : "") + ". A clip that shows one loses that frame.");
        if (meta.Loses.Count > 0)
            lines.Add($"The sheet's {string.Join(", ", meta.Loses)} will be reset to Unity's defaults.");
        if (!meta.WasSprite)
            lines.Add("The texture is not imported as a sprite now; it will be, which changes how anything else using it imports it.");
        return lines.Count == 0 ? null : string.Join("\n", lines);
    }

    private static string Label(GameSheetCheck check) => check switch
    {
        GameSheetCheck.NoOverlap => "No overlaps",
        GameSheetCheck.Coverage => "Everything cut",
        GameSheetCheck.OneFigurePerRect => "One figure each",
        GameSheetCheck.Trimmed => "Trimmed",
        _ => "Feet on one line",
    };

    private static string Summary(GameSheetSlicePlan plan)
    {
        if (plan.Slicing.Cells.Count == 0) return "";
        var rows = plan.Slicing.Cells.Select(c => c.Row).Distinct().Count();
        return $"{plan.Sprites.Count} sprites in {rows} row(s). {GameSheetSlice.HowFound(plan.Slicing)}"
               + (plan.CanWrite ? " Check the picture: every figure boxed once, each pivot (amber dot) at its feet on the row's amber line, an effect's at its centre." : "");
    }

    // ---- writing -------------------------------------------------------------------

    /// <summary>Writes what the preview showed and says what happened.</summary>
    internal async Task WriteSlicing()
    {
        if (_plan is not { CanWrite: true } plan || _writing) return;
        _writing = true;
        WriteButton.IsEnabled = false;
        try
        {
            var backups = BackupDirectory;
            var result = await Task.Run(() => GameSheetSlice.Write(plan, backups));
            var wrote = $"Wrote {result.Sprites} sprites into {result.Texture}.meta."
                        + (result.Backup is null ? "" : $" The old .meta was copied first, to {result.Backup}.");
            StatusText.Text = wrote;   // said first; it never waits on Unity
            var unity = await EditorLink.AfterWrite(plan.Root);
            _lastWrite = wrote + " " + (unity.Said ?? "Unity picks it up the next time it has focus.");
        }
        catch (GameWriteBackException e)
        {
            _lastWrite = $"Nothing was written: {e.Message}";
        }
        finally
        {
            _writing = false;
        }
        StatusText.Text = _lastWrite;
        PlanNotice.IsVisible = false;
        // The button stays off until the artist previews again: a second press
        // would be refused anyway, since the .meta it previewed has changed.
        _plan = null;
    }

    // ---- events --------------------------------------------------------------------

    private async void OnWrite(object? sender, RoutedEventArgs e) => await WriteSlicing();

    private void OnClose(object? sender, RoutedEventArgs e) => Close();

    private async void OnSheetCommitted(object? sender, RoutedEventArgs e)
    {
        if (_plan?.Texture != SheetBox.Text?.Trim().Replace('\\', '/')) await Preview();
    }

    private async void OnSheetKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        await Preview();
    }

    private async void OnBrowse(object? sender, RoutedEventArgs e)
    {
        if (_root is null) return;
        var start = await StorageProvider.TryGetFolderFromPathAsync(Path.Combine(_root, "Assets"));
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Choose a sprite sheet in the game",
            AllowMultiple = false,
            SuggestedStartLocation = start,
            FileTypeFilter = [new FilePickerFileType("PNG") { Patterns = ["*.png"] }],
        });
        if (files.Count == 0 || files[0].TryGetLocalPath() is not { } path) return;
        var relative = Path.GetRelativePath(_root, path);
        if (UnityProjectScanner.Inside(_root, relative) is null || relative.StartsWith("..", StringComparison.Ordinal))
        {
            StatusText.Text = "That file is not in the linked game.";
            return;
        }
        SheetBox.Text = relative.Replace('\\', '/');
        await Preview();
    }
}
