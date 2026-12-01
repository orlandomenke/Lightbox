using Avalonia.Platform.Storage;
using Lightbox.App.Services;

namespace Lightbox.App.Views;

/// <summary>
/// Opening a Krita file (<c>.kra</c>) as a new document — animation included.
/// </summary>
/// <remarks>
/// The PSD route's shape, for the PSD route's reasons: in the Open dialog beside
/// Lightbox's own files rather than behind an Import item, opened with no path so
/// Save cannot write a Lightbox document over the Krita one, and a refusal shown
/// as the whole list in one dialog. The one difference is that the read runs on
/// a worker — an animation is many canvases, and the Penitent alone is four
/// seconds of decoding the window should not stand frozen through.
/// </remarks>
public partial class MainWindow
{
    internal static readonly FilePickerFileType KritaFileType = new("Krita document")
    {
        Patterns = ["*.kra"],
    };

    /// <summary>Whether a picked file should go through the Krita reader — by extension, as for PSD.</summary>
    internal static bool IsKritaFile(IStorageFile file) => IsKritaName(file.TryGetLocalPath() ?? file.Name);

    /// <inheritdoc cref="IsKritaFile"/>
    internal static bool IsKritaName(string name) =>
        Path.GetExtension(name).Equals(".kra", StringComparison.OrdinalIgnoreCase);

    private async Task OpenKritaFileAsync(IStorageFile file)
    {
        var path = file.TryGetLocalPath();
        var name = Path.GetFileNameWithoutExtension(path ?? file.Name);
        _vm.AiStatus = $"Opening {name}…";
        try
        {
            byte[] bytes;
            await using (var stream = await file.OpenReadAsync())
            {
                using var buffer = new MemoryStream();
                await stream.CopyToAsync(buffer);
                bytes = buffer.ToArray();
            }

            var imported = await Task.Run(() => KraDocumentImport.Open(bytes, name));
            _vm.OpenDocumentTab(imported.Document, null);
            _vm.AiStatus = imported.Notes.Count == 0
                ? $"Imported {name}."
                : $"Imported {name}. {string.Join(" ", imported.Notes)}";
        }
        catch (Lightbox.Import.KraUnsupportedException refused)
        {
            _vm.AiStatus = $"Could not open {name}.";
            await new NoticeDialog().Show(
                "Cannot open this Krita file",
                $"“{name}” uses {refused.Reasons.Count} feature"
                    + $"{(refused.Reasons.Count == 1 ? "" : "s")} Lightbox has no model for. "
                    + "Changing these in Krita and saving again will let it open.",
                string.Join("\n\n", refused.Reasons.Select(r => "• " + r)))
                .ShowDialog(this);
        }
        catch (Exception ex)
        {
            _vm.AiStatus = $"Could not open {name}.";
            await new NoticeDialog().Show(
                "Cannot open this Krita file",
                $"“{name}” could not be read.",
                ex.Message).ShowDialog(this);
        }
    }
}
