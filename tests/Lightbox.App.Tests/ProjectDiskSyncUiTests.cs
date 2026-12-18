using Avalonia.Headless.XUnit;
using Lightbox.App.ViewModels;
using Lightbox.Core.Projects;

namespace Lightbox.App.Tests;

/// <summary>
/// The docker, the project window and the open tabs follow what was done to
/// the project's folder on disk (reported 2026-12-18): what was made there
/// appears, what was deleted leaves — its open tab keeping its drawing, unsaved
/// — and what was moved keeps its tab.
/// </summary>
[Collection("BrushState")]
public sealed class ProjectDiskSyncUiTests : BrushStateIsolated, IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), $"lightbox-app-disksync-{Guid.NewGuid():N}.lbproj");

    private readonly List<MainViewModel> _built = [];

    public new void Dispose()
    {
        foreach (var vm in _built) vm.ProjectDocker.Dispose();
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        base.Dispose();
    }

    /// <summary>A saved project whose one document is open, filed in "Knight".</summary>
    private (MainViewModel Vm, DocumentTab Tab, DocumentRef Walk) Opened()
    {
        var vm = VmLayers.PaperVm();
        _built.Add(vm);
        vm.NewProject(_root, "Walk");
        var project = vm.ProjectDocker.Project!;
        var knight = ProjectFolders.Add(project.Manifest, "Knight");
        vm.ProjectDocker.Refresh();
        var row = vm.ProjectDocker.Rows.Single(r => r.Animation is not null);
        vm.ProjectDocker.MoveInto(row, knight);
        vm.SaveProject(everything: true);
        vm.ProjectDocker.Refresh();

        var walk = project.Manifest.Documents.Single();
        var tab = vm.Tabs.Single(t => t.Source?.Id == walk.Id);
        return (vm, tab, walk);
    }

    private string Disk(string relative) => Path.Combine(_root, relative.Replace('/', Path.DirectorySeparatorChar));

    [AvaloniaFact]
    public void AFolderMadeOnDiskAppearsInTheDocker()
    {
        var (vm, _, _) = Opened();
        Directory.CreateDirectory(Disk("props"));

        vm.ProjectDocker.Refresh();

        Assert.Contains(vm.ProjectDocker.Rows, r => r is { IsFolder: true, Name: "props" });
    }

    [AvaloniaFact]
    public void AFolderDeletedOnDiskLeavesTheDocker()
    {
        var (vm, _, walk) = Opened();
        Directory.Delete(Disk("knight"), recursive: true);

        vm.ProjectDocker.Refresh();

        Assert.DoesNotContain(vm.ProjectDocker.Rows, r => r is { IsFolder: true, Name: "Knight" });
        Assert.DoesNotContain(vm.ProjectDocker.Rows, r => r.Animation?.Id == walk.Id);
        Assert.Equal(0, vm.ProjectDocker.MissingCount);
    }

    /// <summary>
    /// Decided with the owner: the document leaves the project, and its open
    /// tab stays — with the drawing in it, marked as never saved, so closing it
    /// asks rather than losing what was the only copy.
    /// </summary>
    [AvaloniaFact]
    public void ADocumentDeletedOnDiskKeepsItsTabAsUnsavedWork()
    {
        var (vm, tab, walk) = Opened();
        var doc = tab.Doc;
        File.Delete(vm.ProjectDocker.Project!.PathOf(walk));

        vm.ProjectDocker.Refresh();

        Assert.Contains(tab, vm.Tabs);
        Assert.Same(doc, tab.Doc);
        Assert.Null(tab.Source);
        Assert.False(tab.IsProjectWork);
        Assert.True(tab.IsUnsaved);
        Assert.True(tab.HasWorkToLose);
    }

    /// <summary>
    /// A tab whose document is moved on disk keeps it: the next save writes
    /// where the file went, not where it was.
    /// </summary>
    [AvaloniaFact]
    public void ADocumentMovedOnDiskKeepsItsTabAndSavesWhereItWent()
    {
        var (vm, tab, walk) = Opened();
        var project = vm.ProjectDocker.Project!;
        Directory.CreateDirectory(Disk("props"));
        vm.ProjectDocker.Refresh();
        var leaf = Path.GetFileName(walk.Path);
        File.Move(project.PathOf(walk), Disk($"props/{leaf}"));

        vm.ProjectDocker.Refresh();

        Assert.Same(walk, tab.Source);
        Assert.Equal($"props/{leaf}", walk.Path);
        vm.SaveProject(everything: true);
        Assert.True(File.Exists(Disk($"props/{leaf}")));
        Assert.False(File.Exists(Disk($"knight/{leaf}")));
    }

    /// <summary>
    /// The project window adds folders to the manifest, not to disk, until the
    /// save. A refresh in between — the watcher fires on any write, autosave's
    /// included — must not take that for a deletion.
    /// </summary>
    [AvaloniaFact]
    public void AFolderMadeInLightboxSurvivesARefreshBeforeItIsSaved()
    {
        var (vm, _, _) = Opened();
        var project = vm.ProjectDocker.Project!;
        var fresh = ProjectFolders.Add(project.Manifest, "Backgrounds");

        vm.ProjectDocker.Refresh();

        Assert.Contains(project.Manifest.Folders!, f => f.Id == fresh.Id);
        Assert.Contains(vm.ProjectDocker.Rows, r => r is { IsFolder: true, Name: "Backgrounds" });
    }

    [AvaloniaFact]
    public void TheProjectWindowFollowsTheDisk()
    {
        var (vm, _, _) = Opened();
        var window = new ProjectWindowViewModel(
            vm.ProjectDocker.Project!, () => vm.ProjectDocker.MarkManifestChanged());
        vm.ProjectDocker.SyncedWithDisk += window.Rebuild;
        Directory.CreateDirectory(Disk("props"));

        vm.ProjectDocker.Refresh();

        Assert.Contains(window.Rows, r => r.Name == "props");
    }

    /// <summary>
    /// A folder made on disk keeps its reference images, which get no rows; the
    /// delete has to ask and say so rather than call the folder empty and
    /// delete it recursively (the sensitivity review, 2026-12-18).
    /// </summary>
    [AvaloniaFact]
    public void DeletingAFolderWithFilesTheProjectDoesNotListAsksFirst()
    {
        var (vm, _, _) = Opened();
        Directory.CreateDirectory(Disk("refs"));
        File.WriteAllText(Disk("refs/pose.jpg"), "x");
        vm.ProjectDocker.Refresh();
        vm.ProjectDocker.Selected = vm.ProjectDocker.Rows.Single(r => r is { IsFolder: true, Name: "refs" });

        Assert.True(vm.ProjectDocker.DeleteNeedsConfirmation);
        Assert.Contains("1 other file", vm.ProjectDocker.DeleteWarning);

        var window = new ProjectWindowViewModel(vm.ProjectDocker.Project!);
        var row = window.Rows.Single(r => r.Name == "refs");
        Assert.True(window.DeleteNeedsConfirmation(row));
        Assert.Contains("1 other file", window.DeleteWarning(row));
    }

    /// <summary>A change that came from disk is a change to save: the manifest is now behind.</summary>
    [AvaloniaFact]
    public void AChangeFromDiskMarksTheProjectEdited()
    {
        var (vm, _, _) = Opened();
        var changes = 0;
        vm.ProjectDocker.SyncedWithDisk += () => changes++;
        vm.ProjectDocker.Refresh();
        Assert.Equal(0, changes);

        Directory.CreateDirectory(Disk("props"));
        vm.ProjectDocker.Refresh();

        Assert.Equal(1, changes);
        Assert.Contains("props", vm.ProjectDocker.Status);
    }
}
