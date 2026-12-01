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
/// as the whole list in one dialog. The difference is that the read runs under
/// the opening cover a Lightbox document gets (Q229) — an animation is many
/// canvases, a couple of seconds for the Penitent, and the old document must not
/// take edits while the new one is on its way.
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
        try
        {
            byte[] bytes;
            await using (var stream = await file.OpenReadAsync())
            {
                using var buffer = new MemoryStream();
                await stream.CopyToAsync(buffer);
                bytes = buffer.ToArray();
            }

            var imported = await _vm.ReadWhileOpeningAsync(name, path ?? file.Name, () => KraDocumentImport.Open(bytes, name));
            _vm.OpenDocumentTab(imported.Document, null);
            _vm.AiStatus = imported.Notes.Count == 0
                ? $"Imported {name}."
                : $"Imported {name}. {string.Join(" ", imported.Notes)}";
        }
        catch (Lightbox.Import.KraUnsupportedException refused)
        {
            var notice = KraDocumentImport.Refusal(name, refused.Reasons);
            await new NoticeDialog().Show(notice.Title, notice.Summary, notice.Detail).ShowDialog(this);
        }
        catch (Exception ex)
        {
            await new NoticeDialog().Show(
                "Cannot open this Krita file",
                $"“{name}” could not be read.",
                ex.Message).ShowDialog(this);
        }
    }
}
