using Lightbox.Core.Documents;
using Lightbox.Core.Projects;
using Xunit;

namespace Lightbox.Core.Tests;

/// <summary>
/// The project follows what was done to its folder on disk, outside Lightbox:
/// folders and Lightbox documents made there join it, and what was deleted or
/// moved there is deleted or moved in it (reported 2026-12-18; Q-decision:
/// removed rather than kept as missing, folders and .lightbox.json files only).
/// </summary>
public sealed class ProjectDiskSyncTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("lightbox-disksync").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    /// <summary>What the sync knows was on disk — refreshed by <see cref="Settle"/>.</summary>
    private DiskBaseline _seen = DiskBaseline.Empty;

    /// <summary>Save, and take what is on disk now as known, as the app does after a save.</summary>
    private void Settle(Project project)
    {
        ProjectIo.Save(project);
        _seen = ProjectDiskSync.Baseline(project);
    }

    /// <summary>A saved project: a Knight folder holding "Walk", and "Idle" at the root.</summary>
    private (Project Project, ProjectFolder Knight, DocumentRef Walk, DocumentRef Idle) Saved()
    {
        var project = ProjectIo.Create("Production", _root);
        var knight = ProjectFolders.Add(project.Manifest, "Knight");
        var walk = ProjectIo.AddDocument(project, "Walk", DocumentFactory.CreateDoc(120, 80, 12), knight);
        var idle = ProjectIo.AddDocument(project, "Idle", DocumentFactory.CreateDoc(120, 80, 12));
        Settle(project);
        return (project, knight, walk, idle);
    }

    private string Disk(string relative) => Path.Combine(_root, relative.Replace('/', Path.DirectorySeparatorChar));

    private static void WriteDocument(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, Lightbox.Core.Serialization.DocJson.Serialize(DocumentFactory.CreateDoc(64, 48, 12)));
    }

    // ---- made on disk ----------------------------------------------------------

    [Fact]
    public void AFolderMadeOnDiskJoinsTheProjectUnderItsParent()
    {
        var (project, knight, _, _) = Saved();
        Directory.CreateDirectory(Disk("knight/combat"));
        Directory.CreateDirectory(Disk("props"));

        var report = ProjectDiskSync.Sync(project, _seen);

        var combat = Assert.Single(project.Manifest.Folders!, f => f.Name == "combat");
        Assert.Equal(knight.Id, combat.ParentId);
        Assert.Contains(project.Manifest.Folders!, f => f.Name == "props" && f.ParentId is null);
        Assert.Equal(2, report.FoldersAdded.Count);
    }

    /// <summary>
    /// A folder made on disk keeps its directory as it was made (Q322) — a
    /// rename to the slug raced Explorer's "New folder" while it was still
    /// being named — and the project records it, so the next save does not make
    /// a second directory.
    /// </summary>
    [Fact]
    public void AFolderMadeOnDiskKeepsItsDirectoryAsItWasMade()
    {
        var (project, _, _, _) = Saved();
        Directory.CreateDirectory(Disk("My Walks"));
        WriteDocument(Disk("My Walks/stride.lightbox.json"));

        ProjectDiskSync.Sync(project, _seen);

        var folder = Assert.Single(project.Manifest.Folders!, f => f.Name == "My Walks");
        Assert.Equal("My Walks", folder.Directory);
        Assert.Equal("My Walks", ProjectFolders.PathOf(project.Manifest, folder));
        Assert.False(Directory.Exists(Disk("my-walks")), "the artist's directory was renamed");
        var stride = Assert.Single(project.Manifest.Documents, d => d.Name == "stride");
        Assert.Equal(folder.Id, stride.FolderId);
        Assert.True(File.Exists(project.PathOf(stride)));
    }

    [Fact]
    public void ALightboxDocumentDroppedInAFolderIsFiledThere()
    {
        var (project, knight, _, _) = Saved();
        WriteDocument(Disk("knight/run.lightbox.json"));

        var report = ProjectDiskSync.Sync(project, _seen);

        var run = Assert.Single(report.DocumentsAdded);
        Assert.Equal("run", run.Name);
        Assert.Equal(knight.Id, run.FolderId);
        Assert.Equal("knight/run.lightbox.json", run.Path);
        Assert.NotNull(ProjectIo.LoadDocument(project, run));
    }

    [Fact]
    public void OtherFilesAndLightboxsOwnFoldersAreLeftAlone()
    {
        var (project, _, _, _) = Saved();
        File.WriteAllText(Disk("knight/notes.txt"), "hello");
        Directory.CreateDirectory(Disk(".git"));
        Directory.CreateDirectory(Disk("palettes/extra"));
        WriteDocument(Disk(".autosave/x.lightbox.json"));
        var folders = ProjectFolders.All(project.Manifest).Count;
        var documents = project.Manifest.Documents.Count;

        var report = ProjectDiskSync.Sync(project, _seen);

        Assert.False(report.Changed);
        Assert.Equal(folders, ProjectFolders.All(project.Manifest).Count);
        Assert.Equal(documents, project.Manifest.Documents.Count);
    }

    [Fact]
    public void ADocumentThatIsNotADrawingIsNotImported()
    {
        var (project, _, _, _) = Saved();
        File.WriteAllText(Disk("knight/broken.lightbox.json"), "not json");

        var report = ProjectDiskSync.Sync(project, _seen);

        Assert.Empty(report.DocumentsAdded);
    }

    // ---- deleted on disk -------------------------------------------------------

    [Fact]
    public void ADocumentDeletedOnDiskLeavesTheProject()
    {
        var (project, _, walk, idle) = Saved();
        File.Delete(project.PathOf(idle));

        var report = ProjectDiskSync.Sync(project, _seen);

        Assert.Equal([idle.Id], report.DocumentsRemoved.Select(d => d.Id));
        Assert.DoesNotContain(project.Manifest.Documents, d => d.Id == idle.Id);
        Assert.Contains(project.Manifest.Documents, d => d.Id == walk.Id);
    }

    [Fact]
    public void AFolderDeletedOnDiskLeavesTheProjectWithEverythingInIt()
    {
        var (project, knight, walk, idle) = Saved();
        ProjectFolders.Add(project.Manifest, "Combat", knight);
        Settle(project);
        Directory.Delete(Disk("knight"), recursive: true);

        var report = ProjectDiskSync.Sync(project, _seen);

        Assert.Empty(ProjectFolders.All(project.Manifest));
        Assert.Equal(2, report.FoldersRemoved.Count);
        Assert.Equal([walk.Id], report.DocumentsRemoved.Select(d => d.Id));
        Assert.Contains(project.Manifest.Documents, d => d.Id == idle.Id);

        // And the next save does not bring it back.
        ProjectIo.Save(project);
        Assert.False(Directory.Exists(Disk("knight")));
    }

    /// <summary>
    /// Made in Lightbox and not saved yet: absent from disk because it was
    /// never written, not because someone deleted it. The project window adds
    /// folders straight to the manifest, so this is not only the docker's case.
    /// </summary>
    [Fact]
    public void WorkNotYetWrittenIsNotTakenForADeletion()
    {
        var (project, _, _, _) = Saved();
        var fresh = ProjectFolders.Add(project.Manifest, "Fresh");
        var draft = ProjectIo.AddDocument(project, "Draft", DocumentFactory.CreateDoc(64, 48, 12), fresh);

        var report = ProjectDiskSync.Sync(project, _seen);

        Assert.False(report.Changed);
        Assert.False(_seen.Saw("fresh"));
        Assert.Contains(project.Manifest.Folders!, f => f.Id == fresh.Id);
        Assert.Contains(project.Manifest.Documents, d => d.Id == draft.Id);
    }

    /// <summary>
    /// <i>Remove from project</i> leaves the file and the folder on disk on
    /// purpose; the sync must not read them as new and put them back (the
    /// adversarial pass, 2026-12-18 — they came back with new ids).
    /// </summary>
    [Fact]
    public void WhatWasRemovedFromTheProjectButKeptOnDiskStaysRemoved()
    {
        var (project, knight, walk, idle) = Saved();
        ProjectIo.DetachDocument(project, idle);
        ProjectFolders.Remove(project.Manifest, knight);
        ProjectIo.DetachDocument(project, walk);

        var report = ProjectDiskSync.Sync(project, _seen);

        Assert.False(report.Changed);
        Assert.Empty(project.Manifest.Documents);
        Assert.Empty(ProjectFolders.All(project.Manifest));
    }

    /// <summary>
    /// A re-file changes the recorded path at once and moves the file at the
    /// next save. A sync in between must neither move it back nor delete it.
    /// </summary>
    [Fact]
    public void ARefileNotYetSavedIsNeitherUndoneNorTakenForADeletion()
    {
        var (project, knight, walk, _) = Saved();
        var was = walk.Path;
        ProjectFolders.FileDocument(project.Manifest, walk, null);
        var pending = walk.Path;
        Assert.NotEqual(was, pending);

        var report = ProjectDiskSync.Sync(project, _seen);

        Assert.False(report.Changed);
        Assert.Equal(pending, walk.Path);
        Assert.Null(walk.FolderId);
        Assert.Contains(project.Manifest.Documents, d => d.Id == walk.Id);
        _ = knight;
    }

    /// <summary>A drawing still being copied in is tried again rather than forgotten.</summary>
    [Fact]
    public void ADocumentUnreadableAtFirstIsImportedOnceItCanBeRead()
    {
        var (project, _, _, _) = Saved();
        File.WriteAllText(Disk("knight/run.lightbox.json"), "{ half a fi");
        Assert.Empty(ProjectDiskSync.Sync(project, _seen).DocumentsAdded);

        WriteDocument(Disk("knight/run.lightbox.json"));

        Assert.Single(ProjectDiskSync.Sync(project, _seen).DocumentsAdded);
    }

    // ---- hostile or awkward input (the sensitivity review, 2026-12-18) -------

    /// <summary>
    /// A four-byte gzip header threw <c>InvalidDataException</c> past every
    /// catch — on the watcher, with no action from the artist.
    /// </summary>
    [Theory]
    [InlineData(new byte[] { 0x1f, 0x8b, 0x00, 0x00 })]
    [InlineData(new byte[] { 0x1f, 0x8b, 0x08, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x03, 0xff, 0xff })]
    public void ABrokenGzipFileIsNotImportedAndDoesNotThrow(byte[] bytes)
    {
        var (project, _, _, _) = Saved();
        File.WriteAllBytes(Disk("knight/broken.lightbox.json"), bytes);

        var report = ProjectDiskSync.Sync(project, _seen);

        Assert.Empty(report.DocumentsAdded);
    }

    /// <summary>
    /// <c>_references</c> slugs to <c>references</c>, one of Lightbox's own
    /// directories. A row standing for that looked empty and deleted it whole
    /// (the sensitivity review); kept as itself, it stands for itself.
    /// </summary>
    [Theory]
    [InlineData("_references")]
    [InlineData("Unassigned Documents")]
    [InlineData("-palettes-")]
    public void AFolderNamedLikeOneOfLightboxsOwnStandsForItself(string name)
    {
        var (project, _, _, _) = Saved();
        var ownBefore = Directory.Exists(Disk(ProjectIo.Slug(name)));
        Directory.CreateDirectory(Disk(name));

        var report = ProjectDiskSync.Sync(project, _seen);
        ProjectIo.Save(project);

        var folder = Assert.Single(report.FoldersAdded);
        Assert.Equal(name, ProjectFolders.PathOf(project.Manifest, folder));
        Assert.True(Directory.Exists(Disk(name)));
        Assert.Equal(ownBefore, Directory.Exists(Disk(ProjectIo.Slug(name))));
    }

    /// <summary>
    /// "My Walks" beside an unrelated "my-walks": the row stands for its own
    /// directory, never for the other one and its contents.
    /// </summary>
    [Fact]
    public void AFolderBesideOneOfTheSameSlugStandsForItsOwnDirectory()
    {
        var project = ProjectIo.Create("Production", _root);
        Directory.CreateDirectory(Disk("my-walks"));
        File.WriteAllText(Disk("my-walks/notes.txt"), "someone else's");
        Settle(project);
        ProjectFolders.All(project.Manifest).ToList().ForEach(f => ProjectFolders.Remove(project.Manifest, f));
        Directory.CreateDirectory(Disk("My Walks"));

        var report = ProjectDiskSync.Sync(project, _seen);

        var folder = Assert.Single(report.FoldersAdded);
        Assert.Equal("My Walks", ProjectFolders.PathOf(project.Manifest, folder));
        Assert.Equal(0, ProjectIo.UnlistedFilesUnder(project, folder));
    }

    /// <summary>
    /// The kept directory is the optional half of Q322: a folder Lightbox made
    /// writes no <c>directory</c> key.
    /// </summary>
    [Fact]
    public void AFolderLightboxMadeWritesNoDirectoryKey()
    {
        var (project, _, _, _) = Saved();
        var json = System.Text.Json.JsonSerializer.Serialize(project.Manifest, Lightbox.Core.Serialization.DocJson.Options);
        Assert.DoesNotContain("\"directory\"", json);
    }

    /// <summary>
    /// Renaming the folder inside Lightbox is Lightbox naming the directory:
    /// the kept name gives way to the slug, and the drawings move with it.
    /// </summary>
    [Fact]
    public void RenamingAKeptFolderInLightboxGivesTheDirectoryItsSlug()
    {
        var (project, _, _, _) = Saved();
        Directory.CreateDirectory(Disk("New folder"));
        WriteDocument(Disk("New folder/run.lightbox.json"));
        ProjectDiskSync.Sync(project, _seen);
        var folder = Assert.Single(project.Manifest.Folders!, f => f.Name == "New folder");
        var run = Assert.Single(project.Manifest.Documents, d => d.Name == "run");

        Assert.Equal(ProjectIo.RenameOutcome.Renamed, ProjectIo.RenameFolder(project, folder, "Walks"));

        Assert.Null(folder.Directory);
        Assert.True(Directory.Exists(Disk("walks")));
        Assert.False(Directory.Exists(Disk("New folder")));
        Assert.Equal("walks/run.lightbox.json", run.Path);
        Assert.True(File.Exists(project.PathOf(run)));
    }

    /// <summary>
    /// The race the rename lost: Explorer makes "New folder", the sync takes it
    /// in, and the artist then names it. The directory is still theirs to rename.
    /// </summary>
    [Fact]
    public void ANewFolderRenamedInExplorerAfterTheSyncIsFollowed()
    {
        var (project, _, _, _) = Saved();
        Directory.CreateDirectory(Disk("New folder"));
        ProjectDiskSync.Sync(project, _seen);
        Assert.True(Directory.Exists(Disk("New folder")), "the sync renamed it out from under Explorer");

        Directory.Move(Disk("New folder"), Disk("Backgrounds"));
        ProjectDiskSync.Sync(project, _seen);

        Assert.Contains(project.Manifest.Folders!, f => f.Name == "Backgrounds");
        Assert.DoesNotContain(project.Manifest.Folders!, f => f.Name == "New folder");
    }

    /// <summary>
    /// A folder made on disk keeps its reference images, which have no rows;
    /// the delete has to count them rather than call the folder empty.
    /// </summary>
    [Fact]
    public void FilesTheProjectDoesNotListAreCountedForADelete()
    {
        var (project, knight, _, _) = Saved();
        File.WriteAllText(Disk("knight/ref-01.jpg"), "x");
        Directory.CreateDirectory(Disk("knight/refs"));
        File.WriteAllText(Disk("knight/refs/ref-02.jpg"), "x");

        Assert.Equal(2, ProjectIo.UnlistedFilesUnder(project, knight));
    }

    // ---- moved on disk ---------------------------------------------------------

    [Fact]
    public void ADocumentMovedBetweenFoldersKeepsItsIdentity()
    {
        var (project, knight, walk, _) = Saved();
        var props = ProjectFolders.Add(project.Manifest, "Props");
        Settle(project);
        File.Move(project.PathOf(walk), Disk("props/walk.lightbox.json"));

        var report = ProjectDiskSync.Sync(project, _seen);

        Assert.Equal([walk.Id], report.DocumentsMoved.Select(d => d.Id));
        Assert.Equal(props.Id, walk.FolderId);
        Assert.Equal("props/walk.lightbox.json", walk.Path);
        Assert.Empty(report.DocumentsAdded);
        Assert.Empty(report.DocumentsRemoved);

        // The save leaves it where the artist put it.
        ProjectIo.Save(project);
        Assert.True(File.Exists(Disk("props/walk.lightbox.json")));
        Assert.NotEqual(knight.Id, walk.FolderId);
    }

    [Fact]
    public void AFolderRenamedOnDiskKeepsItsIdentityAndItsDocuments()
    {
        var (project, knight, walk, _) = Saved();
        Directory.Move(Disk("knight"), Disk("hero"));

        var report = ProjectDiskSync.Sync(project, _seen);

        Assert.Equal("hero", knight.Name);
        Assert.Contains(project.Manifest.Folders!, f => f.Id == knight.Id);
        Assert.Equal(knight.Id, walk.FolderId);
        Assert.Equal("hero/walk.lightbox.json", walk.Path);
        Assert.Empty(report.FoldersAdded);
        Assert.Empty(report.FoldersRemoved);
        Assert.Empty(report.DocumentsRemoved);
    }

    [Fact]
    public void AFolderMovedIntoAnotherKeepsItsIdentity()
    {
        var (project, knight, walk, _) = Saved();
        var cast = ProjectFolders.Add(project.Manifest, "Cast");
        Settle(project);
        Directory.Move(Disk("knight"), Disk("cast/knight"));

        ProjectDiskSync.Sync(project, _seen);

        Assert.Equal(cast.Id, knight.ParentId);
        Assert.Equal("cast/knight/walk.lightbox.json", walk.Path);
        Assert.Equal(knight.Id, walk.FolderId);
    }

    // ---- settled -------------------------------------------------------------

    /// <summary>
    /// Once it has caught up, syncing again changes nothing and a save moves
    /// nothing — the watcher fires on the app's own writes, so a sync that is
    /// not a fixed point would chase itself.
    /// </summary>
    [Fact]
    public void ASecondSyncAndASaveChangeNothing()
    {
        var (project, _, _, _) = Saved();
        Directory.CreateDirectory(Disk("My Walks/Fast"));
        WriteDocument(Disk("My Walks/stride.lightbox.json"));
        ProjectDiskSync.Sync(project, _seen);

        var again = ProjectDiskSync.Sync(project, _seen);
        ProjectIo.Save(project);
        var afterSave = ProjectDiskSync.Sync(project, _seen);

        Assert.False(again.Changed);
        Assert.False(afterSave.Changed);
        Assert.True(File.Exists(Disk("My Walks/stride.lightbox.json")));
        Assert.True(Directory.Exists(Disk("My Walks/Fast")));
        Assert.False(Directory.Exists(Disk("my-walks")), "the save made a second directory");
    }

    [Fact]
    public void AProjectWithNoChangesOnDiskReportsNone()
    {
        var (project, _, _, _) = Saved();
        Assert.False(ProjectDiskSync.Sync(project, _seen).Changed);
    }
}
