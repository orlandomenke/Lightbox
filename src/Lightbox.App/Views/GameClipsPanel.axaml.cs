using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Lightbox.App.ViewModels;

namespace Lightbox.App.Views;

/// <summary>The game clips docker's view; everything it does is on <see cref="GameClipsViewModel"/>.</summary>
public partial class GameClipsPanel : UserControl
{
    public GameClipsPanel()
    {
        InitializeComponent();
    }

    /// <summary>
    /// The pool parks a hidden docker outside the window and puts it back when
    /// shown, so arriving in the visual tree is the moment it is looked at — and
    /// the moment it is worth reading the game.
    /// </summary>
    protected override async void OnAttachedToVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (Model is { } model) await model.EnsureScanned();
    }

    private GameClipsViewModel? Model => DataContext as GameClipsViewModel;

    private async void OnLink(object? sender, RoutedEventArgs e)
    {
        if (Model is not { } model || TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage) return;
        var folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "The Unity project whose clips you are redrawing",
            AllowMultiple = false,
        });
        if (folders.Count == 0 || folders[0].TryGetLocalPath() is not { } dir) return;
        await model.Link(dir);
    }

    private async void OnRescan(object? sender, RoutedEventArgs e)
    {
        if (Model is { } model) await model.Rescan();
    }

    private async void OnOpen(object? sender, RoutedEventArgs e)
    {
        if (Model is { } model) await model.OpenSelected();
    }
}
