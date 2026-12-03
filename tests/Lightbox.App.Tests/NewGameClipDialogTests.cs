using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Lightbox.App.Services;
using Lightbox.App.Views;
using static Lightbox.App.Tests.GameLinkGrowTests;

namespace Lightbox.App.Tests;

/// <summary>
/// <c>File ▸ New game clip…</c> (Q315): what Create would make is said before
/// it is pressed, it is off whenever the clip cannot be made, and the write-back
/// dialog then calls a new frame a new sprite.
/// </summary>
public class NewGameClipDialogTests
{
    private static NewGameClipDialog Dialog(string? root, Func<NewGameClipRequest, Task<NewGameClipResult>>? create = null,
        IUnityEditorLink? unity = null)
    {
        var d = new NewGameClipDialog(root, create ?? (r => Task.FromResult(GameClipCreate.Create(root!, r))))
        {
            EditorLink = unity ?? new RecordingEditorLink(),
        };
        d.Show();
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        return d;
    }

    /// <summary>Types into a field; its change event runs through the dispatcher.</summary>
    private static void Type(Window w, string name, string text)
    {
        Find<TextBox>(w, name).Text = text;
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
    }

    private static T Find<T>(Window w, string name) where T : Control =>
        w.FindControl<T>(name) ?? throw new InvalidOperationException($"no {name}");

    [AvaloniaFact]
    public void WithNoGameLinkedCreateIsOffAndTheWindowSaysWhereToLinkOne()
    {
        var d = Dialog(null);
        Assert.False(Find<Button>(d, "CreateButton").IsEnabled);
        Assert.Contains("Game clips docker", Find<TextBlock>(d, "ProblemText").Text);
        Assert.False(Find<Button>(d, "BrowseButton").IsEnabled);
    }

    [AvaloniaFact]
    public void TheFilesCreateWouldMakeAreNamedBeforeItIsPressed()
    {
        using var p = Game();
        var d = Dialog(p.Root);
        Type(d, "FolderBox", "Assets/Hero");
        Type(d, "NameBox", "Run");

        Assert.True(Find<Button>(d, "CreateButton").IsEnabled, Find<TextBlock>(d, "ProblemText").Text);
        Assert.Contains("Run.png and Run.anim, with their .meta files, in Assets/Hero", Find<TextBlock>(d, "StatusText").Text);
        Assert.False(Find<Border>(d, "ProblemNotice").IsVisible);
    }

    [AvaloniaFact]
    public void ANameAlreadyTakenOrAFolderOutsideAssetsTurnsCreateOff()
    {
        using var p = Game();
        p.Write("Assets/Hero/Run.png", "x");
        var d = Dialog(p.Root);
        Type(d, "FolderBox", "Assets/Hero");
        Type(d, "NameBox", "Run");
        Assert.False(Find<Button>(d, "CreateButton").IsEnabled);
        Assert.Contains("Run.png already exists", Find<TextBlock>(d, "ProblemText").Text);

        Type(d, "NameBox", "Walk");
        Type(d, "FolderBox", "ProjectSettings");
        Assert.False(Find<Button>(d, "CreateButton").IsEnabled);
        Type(d, "FolderBox", "Assets/Hero");
        Assert.True(Find<Button>(d, "CreateButton").IsEnabled);
    }

    [AvaloniaFact]
    public async Task CreateMakesTheClipWithTheFieldsAndCloses()
    {
        using var p = Game();
        NewGameClipRequest? asked = null;
        var d = Dialog(p.Root, r =>
        {
            asked = r;
            return Task.FromResult(GameClipCreate.Create(p.Root, r));
        });
        Type(d, "FolderBox", "Assets/Hero");
        Find<NumericUpDown>(d, "CellWidthBox").Value = 48;
        Find<NumericUpDown>(d, "CellHeightBox").Value = 32;
        Find<NumericUpDown>(d, "FpsBox").Value = 8;
        Find<ComboBox>(d, "PivotBox").SelectedIndex = 1;
        Find<CheckBox>(d, "LoopBox").IsChecked = false;

        await d.Create();

        Assert.NotNull(d.Created);
        Assert.Equal(("Walk", 48, 32, 8.0, false, 0.5, 0.5), (asked!.Spec.Name, asked.Spec.CellWidth, asked.Spec.CellHeight,
            asked.Spec.SampleRate, asked.Spec.Loop, asked.Spec.PivotX, asked.Spec.PivotY));
        Assert.True(File.Exists(Path.Combine(p.Root, "Assets", "Hero", "Walk.anim")));
        Assert.False(d.IsVisible);
    }

    [AvaloniaFact]
    public async Task CreatingAClipRefreshesTheOpenUnityEditorSoTheClipIsThereAtOnce()
    {
        // A new clip is a write into the game too (Q321: the refresh follows the write).
        using var p = Game();
        var unity = new RecordingEditorLink(UnityRefreshOutcome.Refreshed);
        var d = Dialog(p.Root, unity: unity);
        Type(d, "FolderBox", "Assets/Hero");

        await d.Create();

        Assert.NotNull(d.Created);
        Assert.Equal([p.Root], unity.Refreshed);
    }

    [AvaloniaFact]
    public async Task AFailedCreateDoesNotAskUnity()
    {
        using var p = Game();
        var unity = new RecordingEditorLink(UnityRefreshOutcome.Refreshed);
        var d = Dialog(p.Root, _ => throw new GameWriteBackException("the disk is full"), unity);
        Type(d, "FolderBox", "Assets/Hero");

        await d.Create();

        Assert.Empty(unity.Refreshed);
    }

    [AvaloniaFact]
    public async Task AFailedCreateSaysWhyAndStaysOpen()
    {
        using var p = Game();
        var d = Dialog(p.Root, _ => throw new GameWriteBackException("the disk is full"));
        Type(d, "FolderBox", "Assets/Hero");

        await d.Create();

        Assert.Null(d.Created);
        Assert.True(d.IsVisible);
        Assert.Contains("Nothing was made: the disk is full", Find<TextBlock>(d, "ProblemText").Text);
        Assert.True(Find<Button>(d, "CreateButton").IsEnabled);
    }

    [AvaloniaFact]
    public async Task TheWriteBackDialogCallsANewFrameANewSprite()
    {
        using var p = Game();
        var doc = Create(p);
        Ink(doc, 0, 0);
        var backups = Path.Combine(Path.GetTempPath(), "lightbox-ngc-" + Guid.NewGuid().ToString("N"));
        var d = new GameWriteBackDialog(doc, p.Root, () => { }) { BackupDirectory = backups, EditorLink = new RecordingEditorLink() };
        d.Show();
        try
        {
            await d.Preview();
            var row = Assert.Single(d.Rows);
            Assert.Equal(("Walk_0", "New sprite"), (row.Name, row.Status));
            Assert.Null(row.Now);
            Assert.NotNull(row.After);
            Assert.Contains("1 new sprite will be added to Assets/Hero/Walk.png; no sprite", d.StatusText.Text);
            Assert.True(d.WriteButton.IsEnabled);

            await d.WriteBack();
            Assert.Contains("Added Walk_0 to Assets/Hero/Walk.png.", d.StatusText.Text);
        }
        finally
        {
            d.Close();
            try { Directory.Delete(backups, recursive: true); } catch (DirectoryNotFoundException) { }
        }
    }
}
