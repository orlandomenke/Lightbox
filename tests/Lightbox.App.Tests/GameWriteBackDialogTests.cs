using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Lightbox.App.Services;
using Lightbox.App.ViewModels;
using Lightbox.App.Views;
using Lightbox.Core.Documents;
using SkiaSharp;
using static Lightbox.App.Tests.GameLinkWriteBackTests;

namespace Lightbox.App.Tests;

/// <summary>
/// The write-back dialog (Q300, step 4 of docs/DESIGN-unity-link.md): the human
/// half of the visual check. Per sprite, what the game has and what it will
/// have; the sheet with the touched cells outlined; nothing written until the
/// artist presses the one button that writes.
/// </summary>
public class GameWriteBackDialogTests : IDisposable
{
    private readonly string _backups = Path.Combine(Path.GetTempPath(), "lightbox-wbd-" + System.Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_backups, recursive: true); } catch (DirectoryNotFoundException) { }
    }

    private GameWriteBackDialog Dialog(Doc doc, string? root, Action? written = null, IUnityEditorLink? unity = null)
    {
        // Never the real CLI here: a machine with Unity open must not change what the suite sees.
        var d = new GameWriteBackDialog(doc, root, written ?? (() => { }))
        {
            BackupDirectory = _backups,
            EditorLink = unity ?? new RecordingEditorLink(),
        };
        d.Show();
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        return d;
    }

    private static T Find<T>(Window w, string name) where T : Control =>
        w.FindControl<T>(name) ?? throw new InvalidOperationException($"no {name}");

    // ---- what it shows -------------------------------------------------------

    [AvaloniaFact]
    public async Task EverySpriteIsShownWithWhatTheGameHasAndWhatItWillHave()
    {
        using var p = Hero();
        var doc = Open(p);
        Fill(doc, 0, OnCanvas(doc, 201), Ink);
        var d = Dialog(doc, p.Root);
        await d.Preview();

        Assert.Equal(3, d.Rows.Count);
        var hero1 = d.Rows.Single(r => r.Name == "Hero_1");
        Assert.NotNull(hero1.Now);
        Assert.NotNull(hero1.After);
        Assert.Equal("Will be written", hero1.Status);
        Assert.Equal("Frame 1", hero1.Frames);
        var hero2 = d.Rows.Single(r => r.Name == "Hero_2");
        Assert.Equal("Not drawn yet", hero2.Status);
        Assert.NotNull(hero2.Now);
        Assert.True(Find<Button>(d, "WriteButton").IsEnabled);
    }

    [AvaloniaFact]
    public async Task TheGameCellNowIsTheGamesOwnPixels()
    {
        using var p = Hero();
        var doc = Open(p);
        Fill(doc, 0, OnCanvas(doc, 201), Ink);
        var d = Dialog(doc, p.Root);
        await d.Preview();

        var row = d.Rows.Single(r => r.Name == "Hero_1");
        using var now = row.NowPixels!;
        using var after = row.AfterPixels!;
        Assert.Equal(HeroCells.Single(c => c.Id == 201).Fill, now.GetPixel(now.Width / 2, now.Height / 2));
        Assert.Equal(Ink, after.GetPixel(after.Width / 2, after.Height / 2));
    }

    [AvaloniaFact]
    public async Task TheSheetIsShownWithTheTouchedCellsOutlined()
    {
        using var p = Hero();
        var doc = Open(p);
        Fill(doc, 0, OnCanvas(doc, 201), Ink);
        var d = Dialog(doc, p.Root);
        await d.Preview();

        var sheet = Assert.Single(d.Sheets);
        Assert.Equal("Assets/Hero.png", sheet.Texture);
        using var picture = sheet.Pixels;
        // The atlas is 160×100, small enough to show 1:1: Hero_1's top-left corner is outlined.
        var cell = InTexture(201);
        Assert.Equal(GameWriteBackDialog.Outline, picture.GetPixel(cell.Left, cell.Top));
        // A cell nobody touches is not.
        var other = InTexture(299);
        Assert.NotEqual(GameWriteBackDialog.Outline, picture.GetPixel(other.Left, other.Top));
    }

    // ---- what it refuses -------------------------------------------------------

    [AvaloniaFact]
    public async Task ACheckerboardSheetIsOfferedToBeMadeTransparentShownFirstThenWritable()
    {
        // Q314: the refusal comes with the fix. One press shows the sheet as it
        // would be; a second makes it so; then the write-back is open.
        using var p = CheckerboardCleanupTests.CheckerHero(rgb: true);
        var doc = Open(p);
        var cell = OnCanvas(doc, 201);
        Fill(doc, 0, SKRectI.Create(cell.Left, cell.Top, cell.Width / 2, cell.Height), Ink);
        var written = 0;
        var unity = new RecordingEditorLink(UnityRefreshOutcome.Refreshed);
        var d = Dialog(doc, p.Root, () => written++, unity);
        await d.Preview();

        var row = Find<Control>(d, "CleanupRow");
        var confirm = Find<Button>(d, "CleanupConfirm");
        Assert.True(row.IsVisible);
        Assert.False(confirm.IsVisible);   // nothing to confirm before the sheet is shown
        Assert.False(Find<Button>(d, "WriteButton").IsEnabled);
        var original = Bytes(p, "Assets/Hero.png");

        await d.PreviewCleanup();
        Assert.Equal(original, Bytes(p, "Assets/Hero.png"));   // shown, not done
        var sheet = Assert.Single(d.Sheets);
        Assert.Contains("transparent", sheet.Texture);
        Assert.Contains(sheet.Pixels.Pixels, c => c.Alpha == 0);
        Assert.True(confirm.IsVisible);   // a separate control writes, never the offer pressed twice
        Assert.Contains(_backups, Find<TextBlock>(d, "CleanupText").Text);   // where the original goes, said before the press

        // A new preview withdraws the cleanup until it lands: nothing previewed
        // against the old plan can be confirmed meanwhile.
        var again = d.Preview();
        Assert.False(confirm.IsVisible);
        await again;
        Assert.Equal(original, Bytes(p, "Assets/Hero.png"));
        await d.PreviewCleanup();

        await d.Clean();

        Assert.Equal(6, ColourType(Bytes(p, "Assets/Hero.png")));
        Assert.Equal(1, written);   // the record's hashes moved: the document is marked changed
        Assert.False(row.IsVisible);
        Assert.True(Find<Button>(d, "WriteButton").IsEnabled, Find<TextBlock>(d, "StatusText").Text);
        Assert.Contains("transparent", Find<TextBlock>(d, "StatusText").Text);
        // Making it transparent is a write into the game, so Unity is told (Q321).
        Assert.Equal([p.Root], unity.Refreshed);
        Assert.Contains(UnityRefresh.Done.Said!, Find<TextBlock>(d, "StatusText").Text);
    }

    [AvaloniaFact]
    public async Task AnythingThatStopsTheWriteIsSaidAndTheButtonIsOff()
    {
        using var p = Hero();
        var doc = Open(p);
        Fill(doc, 0, OnCanvas(doc, 201), Ink);
        doc.Scene.Width += 4;
        var d = Dialog(doc, p.Root);
        await d.Preview();

        var notice = Find<Border>(d, "PlanNotice");
        Assert.True(notice.IsVisible);
        Assert.Contains("warning", notice.Classes);
        Assert.Contains("canvas", Find<TextBlock>(d, "PlanNoticeText").Text);
        Assert.False(Find<Button>(d, "WriteButton").IsEnabled);
    }

    [AvaloniaFact]
    public async Task AFolderThatIsNotTheClipsProjectIsSaidSo()
    {
        using var p = Hero();
        using var other = new Lightbox.Raster.Tests.UnityFixture.Project();
        var doc = Open(p);
        Fill(doc, 0, OnCanvas(doc, 201), Ink);
        var d = Dialog(doc, other.Root);
        await d.Preview();

        Assert.True(Find<Border>(d, "PlanNotice").IsVisible);
        Assert.Contains("Run.anim", Find<TextBlock>(d, "PlanNoticeText").Text);
        Assert.False(Find<Button>(d, "WriteButton").IsEnabled);
    }

    [AvaloniaFact]
    public async Task ClippingIsOfferedOnlyWhenInkSpillsPastACell()
    {
        using var p = Hero();
        var doc = Open(p);
        var cell = OnCanvas(doc, 201);
        Fill(doc, 0, cell, Ink);
        var d = Dialog(doc, p.Root);
        await d.Preview();
        Assert.False(Find<Grid>(d, "ClipRow").IsVisible);

        Fill(doc, 0, SKRectI.Create(cell.Left - 6, cell.Top, 6, cell.Height), Ink);
        await d.Preview();
        Assert.True(Find<Grid>(d, "ClipRow").IsVisible);
        Assert.False(Find<Button>(d, "WriteButton").IsEnabled);
        Assert.Contains("6 px past its cell on the left", d.Rows.Single(r => r.Name == "Hero_1").Reason);

        Find<CheckBox>(d, "ClipBox").IsChecked = true;
        await d.Preview();
        Assert.True(Find<Button>(d, "WriteButton").IsEnabled);
    }

    [AvaloniaFact]
    public async Task ATimingChangeIsSaidAboveTheSpritesAndIsEnoughToWrite()
    {
        using var p = Hero();
        var doc = Open(p);
        var layer = doc.Scene.Layers.First(l => l.Id == doc.GameSource!.Tracks[0].DrawingLayerId);
        (layer.Cels[2].Frame, layer.Cels[3].Frame) = (layer.Cels[3].Frame, layer.Cels[2].Frame);
        var d = Dialog(doc, p.Root);
        await d.Preview();

        Assert.True(Find<Border>(d, "TimingPanel").IsVisible);
        var said = Find<TextBlock>(d, "TimingText").Text!;
        Assert.Contains("Run.anim", said);
        Assert.Contains("instead of Hero_2", said);
        Assert.True(Find<Button>(d, "WriteButton").IsEnabled);

        await d.WriteBack();
        Assert.Contains("Run.anim", Find<TextBlock>(d, "StatusText").Text);
        // Written: the next preview has no timing to show.
        Assert.False(Find<Border>(d, "TimingPanel").IsVisible);
    }

    [AvaloniaFact]
    public async Task UnchangedTimingShowsNoTimingPanel()
    {
        using var p = Hero();
        var doc = Open(p);
        Fill(doc, 0, OnCanvas(doc, 201), Ink);
        var d = Dialog(doc, p.Root);
        await d.Preview();

        Assert.False(Find<Border>(d, "TimingPanel").IsVisible);
    }

    // ---- what it writes ----------------------------------------------------------

    [AvaloniaFact]
    public async Task NothingIsWrittenUntilTheButtonIsPressed()
    {
        using var p = Hero();
        var doc = Open(p);
        Fill(doc, 0, OnCanvas(doc, 201), Ink);
        var before = Bytes(p, "Assets/Hero.png");
        var d = Dialog(doc, p.Root);
        await d.Preview();
        d.Close();

        Assert.Equal(before, Bytes(p, "Assets/Hero.png"));
    }

    [AvaloniaFact]
    public async Task WritingChangesTheFileSaysWhereTheOriginalWentAndMarksTheDocument()
    {
        using var p = Hero();
        var doc = Open(p);
        Fill(doc, 0, OnCanvas(doc, 201), Ink);
        var written = 0;
        var d = Dialog(doc, p.Root, () => written++);
        await d.Preview();

        await d.WriteBack();

        using var after = Read(p);
        var t = InTexture(201);
        Assert.Equal(Ink, after.GetPixel(t.MidX, t.MidY));
        Assert.Equal(1, written);
        var said = Find<TextBlock>(d, "StatusText").Text!;
        Assert.Contains("Hero_1", said);
        Assert.Contains("Assets/Hero.png", said);
        Assert.Contains(_backups, said);
        // The preview is redone against what is on disk now.
        Assert.Equal("Will be written", d.Rows.Single(r => r.Name == "Hero_1").Status);
    }

    [AvaloniaFact]
    public async Task TypingAnotherFolderWithdrawsThePreviewSoNothingCanWriteIt()
    {
        // The plan on screen belongs to the folder it was made for; once the
        // box says something else, Enter or a click must not write the old one.
        using var p = Hero();
        var doc = Open(p);
        Fill(doc, 0, OnCanvas(doc, 201), Ink);
        var before = Bytes(p, "Assets/Hero.png");
        var d = Dialog(doc, p.Root);
        await d.Preview();
        Assert.True(Find<Button>(d, "WriteButton").IsEnabled);

        Find<TextBox>(d, "RootBox").Text = p.Root + "-elsewhere";
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();

        Assert.False(Find<Button>(d, "WriteButton").IsEnabled);
        await d.WriteBack();
        Assert.Equal(before, Bytes(p, "Assets/Hero.png"));
    }

    // ---- the open Unity Editor (Q321) ---------------------------------------------

    [AvaloniaFact]
    public async Task AWriteBackRefreshesTheOpenUnityEditorOnTheGameAndSaysSo()
    {
        using var p = Hero();
        var doc = Open(p);
        Fill(doc, 0, OnCanvas(doc, 201), Ink);
        var unity = new RecordingEditorLink(UnityRefreshOutcome.Refreshed);
        var d = Dialog(doc, p.Root, unity: unity);
        await d.Preview();

        await d.WriteBack();

        Assert.Equal([p.Root], unity.Refreshed);
        var said = Find<TextBlock>(d, "StatusText").Text!;
        Assert.Contains("Hero_1", said);
        Assert.Contains(UnityRefresh.Done.Said!, said);
    }

    [AvaloniaFact]
    public async Task WithNoUnityEditorTheWriteBackSaysNothingAboutUnity()
    {
        using var p = Hero();
        var doc = Open(p);
        Fill(doc, 0, OnCanvas(doc, 201), Ink);
        var unity = new RecordingEditorLink(UnityRefreshOutcome.NoEditor);
        var d = Dialog(doc, p.Root, unity: unity);
        await d.Preview();

        await d.WriteBack();

        Assert.Single(unity.Refreshed);
        Assert.DoesNotContain("Unity", Find<TextBlock>(d, "StatusText").Text!);
    }

    [AvaloniaFact]
    public async Task ARefusedRefreshIsSaidBesideTheWriteNotInPlaceOfIt()
    {
        using var p = Hero();
        var doc = Open(p);
        Fill(doc, 0, OnCanvas(doc, 201), Ink);
        var d = Dialog(doc, p.Root, unity: new RecordingEditorLink(UnityRefreshOutcome.Failed));
        await d.Preview();

        await d.WriteBack();

        var said = Find<TextBlock>(d, "StatusText").Text!;
        Assert.Contains("Hero_1", said);
        Assert.Contains("the Editor said no", said);
    }

    [AvaloniaFact]
    public async Task NothingWrittenMeansUnityIsNotAsked()
    {
        using var p = Hero();
        var doc = Open(p);
        Fill(doc, 0, OnCanvas(doc, 201), Ink);
        var unity = new RecordingEditorLink(UnityRefreshOutcome.Refreshed);
        var d = Dialog(doc, p.Root, unity: unity);
        await d.Preview();
        Find<TextBox>(d, "RootBox").Text = p.Root + "-elsewhere";   // withdraws the plan
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();

        await d.WriteBack();

        Assert.Empty(unity.Refreshed);
    }

    [Fact]
    public void TheApplicationsDialogUsesTheRealEditorLinkByDefault()
    {
        // The seam above is for tests; left alone, the dialog reaches Unity.
        Assert.IsType<UnityCliEditorLink>(GameWriteBackDialog.DefaultEditorLink);
    }

    // ---- where it is reached ------------------------------------------------------

    [Fact]
    public void TheCommandIsRegisteredSoItCanBeFoundAndBound()
    {
        var map = new ShortcutMap();
        var def = Assert.Single(map.Definitions, d => d.Id == "file.writeBackToGame");
        Assert.Equal("File", def.Category);
    }

    [AvaloniaFact]
    public void TheMenuOffersItOnlyOnADocumentOpenedFromAGameClip()
    {
        var vm = new MainViewModel();
        vm.NewDocument(new NewDocumentSettings("Plain", 64, 64, 12, 72, "#ffffff", true));
        Assert.False(vm.CanWriteBackToGame);

        using var p = Hero();
        vm.OpenDocumentTab(Open(p), null);
        Assert.True(vm.CanWriteBackToGame);
    }

    [AvaloniaFact]
    public void ClosingTheLastTabTakesTheMenuItemAway()
    {
        var vm = new MainViewModel();
        using var p = Hero();
        vm.OpenDocumentTab(Open(p), null);
        var told = false;
        vm.PropertyChanged += (_, e) => told |= e.PropertyName == nameof(MainViewModel.CanWriteBackToGame);

        vm.CloseTab(vm.ActiveTab!);

        Assert.True(told);
        Assert.False(vm.CanWriteBackToGame);
    }

    [AvaloniaFact]
    public void AWriteBackMarksTheTabChangedSoTheNewHashesAreSaved()
    {
        var vm = new MainViewModel();
        using var p = Hero();
        vm.OpenDocumentTab(Open(p), null);
        vm.ActiveTab!.MarkSaved();   // as if it had just been saved
        Assert.False(vm.ActiveTab!.IsDirty);

        vm.NoteGameSourceWritten();

        Assert.True(vm.ActiveTab!.IsDirty);
    }
}
