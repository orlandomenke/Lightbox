using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Lightbox.App.Services;
using Lightbox.Import.Unity;

namespace Lightbox.App.Views;

/// <summary>
/// <c>File ▸ New game clip…</c> (Q315): a sprite clip that starts empty in the
/// linked Unity game, grown by each write-back. docs/DESIGN-unity-link.md
/// "Growing a sheet that starts empty".
/// </summary>
public partial class NewGameClipDialog : Window
{
    private readonly string? _root;
    private readonly Func<NewGameClipRequest, Task<NewGameClipResult>>? _create;
    private bool _creating;
    private bool _ready;   // the fields' own initial values raise their change events before every field exists

    /// <summary>
    /// Told once the clip's files are made, so the open Unity Editor shows the
    /// clip at once (Q321). The dialog closes without waiting, and says nothing.
    /// </summary>
    public IUnityEditorLink? EditorLink { get; init; } = GameWriteBackDialog.DefaultEditorLink;

    /// <summary>What was made, once Create succeeded; null until then.</summary>
    public NewGameClipResult? Created { get; private set; }

    /// <summary>The designer's constructor; the application always uses the other one.</summary>
    public NewGameClipDialog()
    {
        InitializeComponent();
    }

    /// <param name="gameRoot">The linked game's folder, or null when nothing is linked.</param>
    /// <param name="create">Makes the clip and opens its document: the clips docker's, so the two share one gate.</param>
    public NewGameClipDialog(string? gameRoot, Func<NewGameClipRequest, Task<NewGameClipResult>> create) : this()
    {
        _root = gameRoot;
        _create = create;
        _ready = true;
        Validate();
    }

    /// <summary>The request the fields describe now.</summary>
    internal NewGameClipRequest Request()
    {
        var feet = PivotBox.SelectedIndex != 1;
        return new NewGameClipRequest(
            FolderBox.Text?.Trim().Replace('\\', '/').TrimEnd('/') ?? "",
            new UnityNewClipSpec(
                NameBox.Text?.Trim() ?? "",
                (int)(CellWidthBox.Value ?? 0),
                (int)(CellHeightBox.Value ?? 0),
                (double)(FpsBox.Value ?? 0),
                LoopBox.IsChecked == true,
                PivotX: 0.5,
                PivotY: feet ? 0 : 0.5));
    }

    /// <summary>Says what Create would make, or why it cannot, and turns the button on only when it can.</summary>
    internal void Validate()
    {
        if (_creating || !_ready) return;
        string? problem;
        if (_root is null) problem = "No game is linked. Link the Unity project in the Game clips docker (Window menu), then make clips here.";
        else
        {
            var request = Request();
            problem = request.Spec.CellWidth is < 1 or > UnityGridSheet.MaxCell || request.Spec.CellHeight is < 1 or > UnityGridSheet.MaxCell
                ? $"A cell is 1 to {UnityGridSheet.MaxCell} px on each side."
                : GameClipCreate.Problem(_root, request);
            if (problem is null)
            {
                var grid = UnityGridSheet.For(request.Spec.CellWidth, request.Spec.CellHeight);
                StatusText.Text = $"Creates {request.Spec.Name}.png and {request.Spec.Name}.anim, with their .meta files, in {request.Folder}. "
                    + $"Write-backs add frames {grid.Columns} to a row and grow the sheet upward; no sprite moves.";
            }
        }
        ProblemNotice.IsVisible = problem is not null;
        ProblemText.Text = problem is null ? null : char.ToUpperInvariant(problem[0]) + problem[1..] + (problem.EndsWith('.') ? "" : ".");
        if (problem is not null) StatusText.Text = null;
        CreateButton.IsEnabled = problem is null;
        BrowseButton.IsEnabled = _root is not null;
    }

    /// <summary>Makes the clip; closes on success, says why on failure.</summary>
    internal async Task Create()
    {
        if (_create is null || _creating || !CreateButton.IsEnabled) return;
        _creating = true;
        CreateButton.IsEnabled = false;
        try
        {
            Created = await _create(Request());
            // Not awaited: there is no result line to add to, and the artist's
            // new document must not wait on Unity. AfterWrite never throws.
            if (_root is not null) _ = EditorLink.AfterWrite(_root);
            Close();
        }
        catch (GameWriteBackException e)
        {
            ProblemNotice.IsVisible = true;
            ProblemText.Text = $"Nothing was made: {e.Message}";
            StatusText.Text = null;
        }
        finally
        {
            _creating = false;
            if (Created is null) CreateButton.IsEnabled = true;
        }
    }

    // ---- events --------------------------------------------------------------------

    private void OnFieldChanged(object? sender, TextChangedEventArgs e) => Validate();

    private void OnNumberChanged(object? sender, NumericUpDownValueChangedEventArgs e) => Validate();

    private async void OnCreate(object? sender, RoutedEventArgs e) => await Create();

    private void OnCancel(object? sender, RoutedEventArgs e) => Close();

    private async void OnBrowse(object? sender, RoutedEventArgs e)
    {
        if (_root is null) return;
        var start = await StorageProvider.TryGetFolderFromPathAsync(Path.Combine(_root, "Assets"));
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Choose a folder in the game for the clip",
            AllowMultiple = false,
            SuggestedStartLocation = start,
        });
        if (folders.Count == 0 || folders[0].TryGetLocalPath() is not { } path) return;
        var relative = Path.GetRelativePath(_root, path).Replace('\\', '/');
        if (relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative))
        {
            ProblemNotice.IsVisible = true;
            ProblemText.Text = "That folder is not in the linked game.";
            return;
        }
        FolderBox.Text = relative;
    }
}
