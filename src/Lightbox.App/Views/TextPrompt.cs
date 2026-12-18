using Avalonia.Controls;

namespace Lightbox.App.Views;

/// <summary>
/// The one-field modal every "what is it called" gesture uses.
/// </summary>
/// <remarks>
/// Extracted from <c>MainWindow.PromptForText</c> when the project window
/// started creating documents and folders too — two copies of this dialog is
/// two chances for the name-entry rule (<see cref="Controls.NameEntry"/>, B107's stem included) to hold in one and not the other.
/// Returns null when the user cancels, which is not the same as an empty
/// string, and the callers rely on the difference.
/// </remarks>
internal static class TextPrompt
{
    public static async Task<string?> ShowAsync(Window owner, string title, string label, string initial)
    {
        var box = new TextBox { Text = initial, PlaceholderText = label };
        // Focus, and the offer selected so typing replaces it — except a
        // folder stem ("Knight - "), which B107 has typing continue.
        Controls.NameEntry.SetSelectOnShow(box, true);
        string? answer = null;

        var dialog = new Window
        {
            Title = title,
            Width = 320,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        var ok = new Button { Content = "Save", IsDefault = true, MinWidth = 72 };
        var cancel = new Button { Content = "Cancel", IsCancel = true, MinWidth = 72 };
        ok.Click += (_, _) =>
        {
            answer = box.Text ?? "";
            dialog.Close();
        };
        cancel.Click += (_, _) => dialog.Close();

        dialog.Content = new StackPanel
        {
            Margin = new Avalonia.Thickness(14),
            Spacing = 10,
            Children =
            {
                new TextBlock { Text = label, Opacity = 0.8 },
                box,
                new StackPanel
                {
                    Orientation = Avalonia.Layout.Orientation.Horizontal,
                    HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
                    Spacing = 6,
                    Children = { cancel, ok },
                },
            },
        };
        await dialog.ShowDialog(owner);
        return answer;
    }
}
