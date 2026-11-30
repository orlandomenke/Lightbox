using Lightbox.Core.Documents;
using Lightbox.Core.Projects;

namespace Lightbox.Core.Tests;

/// <summary>
/// B506: a new document or sheet is given a path nobody else's file is at — not
/// another entry's in the manifest, and not a file kept on disk after its entry
/// was removed from the project (B87 keeps the file). Before this, a path was
/// unique only against the names in the manifest, so "Remove from project" on
/// Run and then a new Run — easy now game clips open with names like Run and
/// Idle — wrote the new drawing over the kept one on the next save.
/// </summary>
public sealed class NewPathsNeverClaimAFileTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"lightbox-b506-{Guid.NewGuid():N}.lbproj");

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private static Doc Drawing(int frames) { var d = DocumentFactory.CreateDoc(32, 32, 12); d.Scene.FrameCount = frames; return d; }

    [Fact]
    public void ADocumentKeptOnDiskIsNotOverwrittenByANewOneOfTheSameName()
    {
        var project = ProjectIo.Create("Game", _root);
        var kept = ProjectIo.AddDocument(project, "Run", Drawing(3));
        ProjectIo.Save(project);
        var keptPath = project.PathOf(kept);
        var keptBytes = File.ReadAllBytes(keptPath);

        // Remove from project: the entry goes, the file stays (B87).
        ProjectIo.DetachDocument(project, kept);
        var fresh = ProjectIo.AddDocument(project, "Run", Drawing(7));
        ProjectIo.Save(project);

        Assert.NotEqual(kept.Path, fresh.Path);
        Assert.Equal(keptBytes, File.ReadAllBytes(keptPath));
        Assert.True(File.Exists(project.PathOf(fresh)));
    }

    [Fact]
    public void APathAnotherEntryAlreadyHoldsIsNotHandedOutAgain()
    {
        // An entry's path need not match its name — an older layout, or a file
        // filed by hand. The next document named like the file must not share it.
        var project = ProjectIo.Create("Game", _root);
        var walk = ProjectIo.AddDocument(project, "Walk", Drawing(2));
        walk.Path = $"{ProjectIo.DocumentsDir}/run.lightbox.json";

        var run = ProjectIo.AddDocument(project, "Run", Drawing(2));

        Assert.NotEqual(walk.Path, run.Path, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void ASheetKeptOnDiskIsNotOverwrittenByANewOneOfTheSameName()
    {
        var project = ProjectIo.Create("Game", _root);
        ProjectSheets.Add(project, "Hero", null);
        var keptRef = project.Manifest.Sheets!.Single();
        ProjectIo.Save(project);
        var keptPath = Path.Combine(_root, keptRef.Path.Replace('/', Path.DirectorySeparatorChar));
        var keptBytes = File.ReadAllBytes(keptPath);

        ProjectSheets.Remove(project, keptRef);
        ProjectSheets.Add(project, "Hero", null);
        var freshRef = project.Manifest.Sheets!.Single();
        ProjectIo.Save(project);

        Assert.NotEqual(keptRef.Path, freshRef.Path);
        Assert.Equal(keptBytes, File.ReadAllBytes(keptPath));
    }

    [Fact]
    public void RemovingAFolderBringsItsDocumentsHomeBesideAKeptFileNotOverIt()
    {
        // B87 sends a removed folder's documents to the project root; one of
        // them named like a file kept there must not land on it.
        var project = ProjectIo.Create("Game", _root);
        var kept = ProjectIo.AddDocument(project, "Walk", Drawing(2));
        ProjectIo.Save(project);
        var keptPath = project.PathOf(kept);
        var keptBytes = File.ReadAllBytes(keptPath);
        ProjectIo.DetachDocument(project, kept);

        var shots = ProjectFolders.Add(project.Manifest, "Shots");
        var walk = ProjectIo.AddDocument(project, "Walk", Drawing(5), shots);
        foreach (var d in ProjectFolders.Remove(project.Manifest, shots))
            ProjectFolders.FileDocument(project.Manifest, d, null, ProjectIo.Occupied(project));
        ProjectIo.Save(project);

        Assert.NotEqual(kept.Path, walk.Path, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(keptBytes, File.ReadAllBytes(keptPath));
    }

    [Fact]
    public void AnUnsavedRootDocumentRenamedOntoAKeptFileLandsBesideIt()
    {
        // The legacy root-shaped path takes the renamed-leaf branch, whose move
        // refuses an occupied destination only when there is a source file.
        var project = ProjectIo.Create("Game", _root);
        var kept = ProjectIo.AddDocument(project, "B", Drawing(2));
        kept.Path = "b.lightbox.json";
        ProjectIo.Save(project);
        var keptBytes = File.ReadAllBytes(project.PathOf(kept));
        ProjectIo.DetachDocument(project, kept);

        var a = ProjectIo.AddDocument(project, "A", Drawing(2));
        a.Path = "a.lightbox.json";   // never saved: no source file
        Assert.Equal(ProjectIo.RenameOutcome.Renamed, ProjectIo.RenameDocument(project, a, "B"));
        ProjectIo.Save(project);

        Assert.NotEqual("b.lightbox.json", a.Path, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(keptBytes, File.ReadAllBytes(Path.Combine(_root, "b.lightbox.json")));
    }

    [Fact]
    public void ASavedDocumentRefiledIntoAFolderIsWhereTheManifestSays()
    {
        // The guardian's catch on the first cut: the file moved to run, the
        // manifest recorded run-2, and the row pointed at nothing.
        var project = ProjectIo.Create("Game", _root);
        var run = ProjectIo.AddDocument(project, "Run", Drawing(2));
        ProjectIo.Save(project);
        var art = ProjectFolders.Add(project.Manifest, "Art");

        Assert.True(ProjectIo.RefileDocument(project, run, art));

        Assert.True(File.Exists(project.PathOf(run)), run.Path);
        Assert.Equal(art.Id, run.FolderId);
        Assert.DoesNotContain("-2", run.Path);
    }

    [Fact]
    public void ARootLevelDocumentRenamesWithoutHanging()
    {
        // Save As into the project root records a path with no folder; its
        // rename must find a name, not loop on a rooted "/name" candidate.
        var project = ProjectIo.Create("Game", _root);
        var run = ProjectIo.AddDocument(project, "Run", Drawing(2));
        run.Path = "run.lightbox.json";
        ProjectIo.Save(project);

        var rename = Task.Run(() => ProjectIo.RenameDocument(project, run, "Walk"));
        Assert.True(rename.Wait(TimeSpan.FromSeconds(10)), "the rename hung");
        Assert.Equal(ProjectIo.RenameOutcome.Renamed, rename.Result);
        Assert.Equal("walk.lightbox.json", run.Path);
        Assert.True(File.Exists(project.PathOf(run)));
    }

    [Fact]
    public void WhenEveryNameIsTakenThePathIsRefusedNotSpunOn()
    {
        var manifest = new ProjectManifest();
        var run = new DocumentRef { Name = "Run" };
        manifest.Documents.Add(run);
        var call = Task.Run(() => ProjectFolders.PathFor(manifest, run, null, _ => true));
        var e = Assert.Throws<AggregateException>(() => call.Wait(TimeSpan.FromSeconds(10)));
        Assert.IsType<IOException>(e.InnerException);
    }

    [Fact]
    public void ADocumentsOwnFileIsNotCountedAgainstIt()
    {
        // Refiling or renaming to where it already is must not grow a "-2".
        var project = ProjectIo.Create("Game", _root);
        var run = ProjectIo.AddDocument(project, "Run", Drawing(2));
        ProjectIo.Save(project);

        Assert.Equal(run.Path, ProjectIo.PathFor(project, run, null));
    }
}
