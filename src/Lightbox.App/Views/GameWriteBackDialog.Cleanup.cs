using Avalonia.Interactivity;
using Lightbox.App.Rendering;
using Lightbox.App.Services;
using Lightbox.Import.Unity;

namespace Lightbox.App.Views;

/// <summary>
/// The fix offered beside a checkerboard refusal (Q314): make the sheet really
/// transparent. Never part of a write-back, because it changes pixels outside
/// every cell: the offer shows the sheet as it would be, and a separate control
/// under the explanation writes it.
/// </summary>
public partial class GameWriteBackDialog
{
    private CheckerboardCleanup? _cleanup;

    /// <summary>Offers the fix for the first sheet the plan refused for having no one background colour.</summary>
    private void ShowCleanup(GameWriteBackPlan? plan)
    {
        _cleanup = null;
        CleanupButton.IsEnabled = true;
        CleanupConfirm.IsVisible = false;
        var texture = plan?.MixedBackground.FirstOrDefault();
        CleanupRow.IsVisible = texture is not null;
        CleanupText.Text = texture is null ? null
            : $"If {texture} has a checkerboard painted round its sprites, Lightbox can make that checkerboard really transparent. You see the sheet first.";
    }

    /// <summary>Works out the cleanup and shows the sheet as it would come out, writing nothing.</summary>
    internal async Task PreviewCleanup()
    {
        if (_doc is null || _writing || _plan?.MixedBackground.FirstOrDefault() is not { } texture) return;
        var generation = _generation;
        var root = _plan.Root;
        var options = Options();
        CleanupButton.IsEnabled = false;
        StatusText.Text = $"Looking for the checkerboard in {texture}…";
        try
        {
            var (cleanup, sheet) = await Task.Run(() =>
            {
                var c = GameLinkWriteBack.PlanCleanup(_doc, UnityProjectScanner.Scan(root), texture, options);
                return (c, c.Refused is null ? Cleaned(root, c) : null);
            });
            if (generation != _generation) return;   // the folder or the plan moved on
            if (cleanup.Refused is not null)
            {
                CleanupText.Text = char.ToUpperInvariant(cleanup.Refused[0]) + cleanup.Refused[1..] + ".";
                StatusText.Text = null;
                return;
            }
            _cleanup = cleanup;
            Sheets.Clear();
            if (sheet is not null) Sheets.Add(sheet);
            CleanupText.Text = $"The checkerboard is {cleanup.Colours!.Light.Hex} and {cleanup.Colours.Dark.Hex}: "
                + $"{cleanup.Keyed:N0} pixels joined to the sheet's edge become transparent, below. Art in those colours "
                + "that touches the background goes with them, so check the picture. "
                + (BackupDirectory is null ? "No copy of the original is kept." : $"The original is copied to {BackupDirectory} first.");
            CleanupConfirm.IsVisible = true;
            StatusText.Text = "Nothing has been written. Every clip that uses this sheet changes with it, and Unity reimports it.";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException or GameWriteBackException)
        {
            if (generation != _generation) return;
            CleanupText.Text = $"The sheet could not be read: {e.Message}";
            CleanupButton.IsEnabled = true;
        }
    }

    /// <summary>Writes the cleanup the preview showed, says what happened, and previews the write-back again.</summary>
    internal async Task Clean()
    {
        if (_doc is null || _writing || _cleanup is not { } cleanup) return;
        _writing = true;
        ++_generation;
        SetBusy(true);
        StatusText.Text = "Making the sheet transparent…";
        var options = Options();
        try
        {
            var result = await Task.Run(() => GameLinkWriteBack.Clean(_doc, cleanup, options));
            _lastWrite = $"Made {result.Texture} transparent: {result.Keyed:N0} pixels of checkerboard."
                + (result.Backup is null ? "" : $" The original is copied to {Path.GetDirectoryName(result.Backup)}.");
            _written?.Invoke();
            StatusText.Text = _lastWrite;   // said first; it never waits on Unity
            if (_previewedRoot is { Length: > 0 } root && (await EditorLink.AfterWrite(root)).Said is { } unity)
                _lastWrite += " " + unity;
        }
        catch (GameWriteBackException e)
        {
            _lastWrite = e.Message.Length > 0 ? char.ToUpperInvariant(e.Message[0]) + e.Message[1..] : "The cleanup stopped.";
        }
        finally
        {
            _writing = false;
            SetBusy(false);
        }
        await Preview();
    }

    private static GameWriteBackSheet? Cleaned(string root, CheckerboardCleanup cleanup)
    {
        try
        {
            var full = UnityProjectScanner.Inside(root, cleanup.Texture);
            if (full is null || UnityProjectScanner.IsLink(full)) return null;
            using var stream = File.OpenRead(full);
            using var rows = PngRows.Open(stream, cleanup.Texture);
            var (picture, w, h, _) = Sample(rows, cleanup.KeyedAt);
            using var bmp = Cell(picture, w, h)!;
            return new GameWriteBackSheet
            {
                Texture = $"{cleanup.Texture}, made transparent",
                Width = w,
                Height = h,
                Bytes = picture,
                Image = ThumbnailRenderer.RenderChecker(bmp, w, h),
            };
        }
        catch (Exception e) when (e is FormatException or IOException or UnauthorizedAccessException)
        {
            return null;   // a picture only; the cleanup's own checks decide
        }
    }

    private async void OnCleanup(object? sender, RoutedEventArgs e) => await PreviewCleanup();

    private async void OnCleanupConfirm(object? sender, RoutedEventArgs e) => await Clean();
}
