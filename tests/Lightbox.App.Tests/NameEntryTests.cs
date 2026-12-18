using System.Text.RegularExpressions;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Lightbox.App.Controls;
using Lightbox.App.ViewModels;

namespace Lightbox.App.Tests;

/// <summary>
/// A box that asks for a name offers one, and the offer is selected so typing
/// replaces it — everywhere, not per dialog (reported 2026-12-18).
/// </summary>
public class NameEntryTests
{
    [Fact]
    public void AnOfferedNameIsSelectedWhole()
    {
        Assert.Equal((0, 10), NameEntry.OfferedSelection("Document 7"));
        Assert.Equal((0, 6), NameEntry.OfferedSelection("Folder"));
    }

    [Fact]
    public void AFolderStemIsContinuedNotReplaced()
    {
        // B107: "Knight - " is the start of the name, so the caret goes after
        // it and nothing is selected — typing "walk" makes "Knight - walk".
        var stem = $"Knight{ProjectViewModel.NameSeparator}";
        Assert.Equal((stem.Length, stem.Length), NameEntry.OfferedSelection(stem));
    }

    [Fact]
    public void NothingOfferedSelectsNothing() =>
        Assert.Equal((0, 0), NameEntry.OfferedSelection(null));

    [AvaloniaFact]
    public void ABoxShownWithAnOfferHasItSelectedAndFocused()
    {
        var box = new TextBox { Text = "Untitled" };
        NameEntry.SetSelectOnShow(box, true);
        var window = new Window { Content = box };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        Assert.True(box.IsFocused);
        Assert.Equal("Untitled", box.SelectedText);

        // Typing replaces the offer.
        box.RaiseEvent(new TextInputEventArgs { RoutedEvent = InputElement.TextInputEvent, Text = "Walk" });
        Assert.Equal("Walk", box.Text);
        window.Close();
    }

    [AvaloniaFact]
    public void AnInlineRenameBoxSelectsTheNameEachTimeItOpens()
    {
        var label = new Button { Content = "x" };
        var box = new TextBox { Text = "Layer 3", IsVisible = false };
        NameEntry.SetSelectOnShow(box, true);
        var window = new Window { Content = new StackPanel { Children = { label, box } } };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        Assert.False(box.IsFocused);

        box.IsVisible = true;
        Dispatcher.UIThread.RunJobs();
        Assert.True(box.IsFocused);
        Assert.Equal("Layer 3", box.SelectedText);

        // Closed, the caret moved, and opened again: selected again.
        box.IsVisible = false;
        label.Focus();
        box.CaretIndex = 2;
        box.ClearSelection();
        Dispatcher.UIThread.RunJobs();
        box.IsVisible = true;
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("Layer 3", box.SelectedText);
        window.Close();
    }

    /// <summary>
    /// The app-wide half: every inline rename box in the UI — a TextBox shown
    /// by <c>IsRenaming</c> — carries the behaviour. A new docker that adds
    /// one without it fails here rather than in the artist's hands.
    /// </summary>
    [Fact]
    public void EveryRenameBoxInTheUiSelectsItsName()
    {
        var views = Path.Combine(RepoRoot(), "src", "Lightbox.App");
        var missing = new List<string>();
        foreach (var file in Directory.EnumerateFiles(views, "*.axaml", SearchOption.AllDirectories))
        {
            var xaml = File.ReadAllText(file);
            foreach (Match box in Regex.Matches(xaml, @"<TextBox\b[^>]*>", RegexOptions.Singleline))
            {
                if (!box.Value.Contains("{Binding IsRenaming}")) continue;
                if (box.Value.Contains("NameEntry.SelectOnShow=\"True\"")) continue;
                var line = xaml[..box.Index].Count(c => c == '\n') + 1;
                missing.Add($"{Path.GetFileName(file)}:{line}");
            }
        }
        Assert.True(missing.Count == 0, "rename boxes without NameEntry.SelectOnShow: " + string.Join(", ", missing));
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "src"))) dir = dir.Parent;
        return dir!.FullName;
    }
}
