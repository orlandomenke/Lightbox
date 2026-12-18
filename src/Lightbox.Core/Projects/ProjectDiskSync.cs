using Lightbox.Core.Serialization;

namespace Lightbox.Core.Projects;

/// <summary>What a <see cref="ProjectDiskSync.Sync"/> changed in the project.</summary>
public sealed record DiskSyncReport(
    IReadOnlyList<ProjectFolder> FoldersAdded,
    IReadOnlyList<ProjectFolder> FoldersMoved,
    IReadOnlyList<ProjectFolder> FoldersRemoved,
    IReadOnlyList<DocumentRef> DocumentsAdded,
    IReadOnlyList<DocumentRef> DocumentsMoved,
    IReadOnlyList<DocumentRef> DocumentsRemoved)
{
    public bool Changed =>
        FoldersAdded.Count + FoldersMoved.Count + FoldersRemoved.Count
        + DocumentsAdded.Count + DocumentsMoved.Count + DocumentsRemoved.Count > 0;

    public static DiskSyncReport None { get; } = new([], [], [], [], [], []);
}

/// <summary>
/// What the sync last saw in the project's folder: every artist directory and
/// every <c>.lightbox.json</c>, project-relative. A change on disk is the
/// difference between this and what is there now.
/// </summary>
public sealed class DiskBaseline
{
    internal HashSet<string> Paths { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Files that would not read as a drawing, by the length and time they had
    /// then — tried again when either changes, not on every look.
    /// </summary>
    internal Dictionary<string, (long Length, DateTime Written)> Unreadable { get; } =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Nothing seen: the first sync deletes nothing, and imports what the manifest does not explain.</summary>
    public static DiskBaseline Empty => new();

    public bool Saw(string relative) => Paths.Contains(relative);
}

/// <summary>
/// Bring the manifest in line with what was done to the project's folder on
/// disk, outside Lightbox — the other half of a two-way sync whose first half
/// is <see cref="ProjectIo.Save"/>.
/// </summary>
/// <remarks>
/// <para>
/// Reported 2026-12-18: "If I create folders in the project folder, show them
/// in the project docker and window. If I delete or move folder (incl files)
/// update the docker and project window." Until this the manifest was the
/// record and the disk a mirror only Lightbox wrote: a folder made in Explorer
/// never appeared, a deleted one stayed as a "not on disk" row that the next
/// save recreated, and a moved file was moved back home by the save.
/// </para>
/// <para>
/// <b>Decided with the owner (Q322):</b> something deleted on disk leaves the
/// project (an open tab of it keeps its drawing, which is the surface's job);
/// folders and <c>.lightbox.json</c> documents are imported, other files are
/// not — the project has no row for them. Lightbox's own top-level folders and
/// anything hidden are never touched (<see cref="ProjectIo.SystemFolders"/>).
/// </para>
/// <para>
/// <b>A change is a difference from the <see cref="DiskBaseline"/>, never a
/// difference from the manifest.</b> The manifest and the disk disagree for
/// reasons of Lightbox's own all the time, and none of them is the artist
/// working in a file manager: <i>Remove from project</i> leaves the file on
/// disk on purpose, a re-file changes the recorded path and the save moves the
/// file later, the project window adds folders the save writes. Reading any of
/// those as a change on disk undid the artist — the removed file came back
/// with a new id, the re-file was put back (the adversarial pass, 2026-12-18).
/// So only a path that was seen and is gone is a deletion, and only a path that
/// was not seen is an addition or the far end of a move.
/// </para>
/// <para>
/// <b>Gone means read and not there.</b> <c>Directory.Exists</c> says false on
/// any error, so a share that drops for a moment would have read as the whole
/// project deleted. Absence is taken only from a directory that was listed
/// successfully, and a root that stops resolving abandons the sync (the
/// sensitivity review, 2026-12-18).
/// </para>
/// <para>
/// <b>Identity survives a move.</b> A folder that vanished from one place and
/// appeared in another under the same name, or beside itself under another
/// name holding the same files, is the same folder — so its id, glyph, notes
/// and declarations survive, and documents below it keep theirs. A document is
/// matched the same way, by file name. A match must be unique on both sides;
/// anything ambiguous is a removal and an addition, which loses nothing on disk.
/// </para>
/// <para>
/// <b>A fixed point.</b> The watcher fires on Lightbox's own writes, so after
/// one sync another changes nothing and neither does the save that follows.
/// That is why a folder made on disk as <c>My Walks</c> has its directory
/// renamed to <c>my-walks</c>: a project's directories are its folders' names
/// slugged (<see cref="ProjectFolders.PathOf"/>), and leaving it would have the
/// next save make a second directory and move the files into it. A directory
/// that cannot take that name — it is one of Lightbox's own, it is taken, the
/// rename is refused — is left as it is and not imported.
/// </para>
/// </remarks>
public static class ProjectDiskSync
{
    private const string DocumentSuffix = ".lightbox.json";
    private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;

    /// <summary>
    /// Larger than this, a file that appears is not opened to see whether it is
    /// a drawing: the read is on the UI thread, and the plain-JSON path has no
    /// inflation cap.
    /// </summary>
    public const long LargestImport = 512L * 1024 * 1024;

    /// <summary>What is in the project's folder now — taken when a project is opened and after a save.</summary>
    public static DiskBaseline Baseline(Project project)
    {
        var baseline = new DiskBaseline();
        if (string.IsNullOrEmpty(project.Root) || !Directory.Exists(project.Root)) return baseline;
        var scan = Scan.Of(project);
        foreach (var dir in scan.Directories) baseline.Paths.Add(dir);
        foreach (var file in scan.Files) baseline.Paths.Add(file);
        return baseline;
    }

    /// <param name="baseline">
    /// What the previous sync or <see cref="Baseline"/> saw, brought up to date
    /// by this one.
    /// </param>
    public static DiskSyncReport Sync(Project project, DiskBaseline baseline)
    {
        if (string.IsNullOrEmpty(project.Root) || !Directory.Exists(project.Root)) return DiskSyncReport.None;
        var scan = Scan.Of(project);
        if (scan.RootUnreadable || !Directory.Exists(project.Root)) return DiskSyncReport.None;

        var manifest = project.Manifest;
        var seen = baseline.Paths;

        var foldersAdded = new List<ProjectFolder>();
        var foldersMoved = new List<ProjectFolder>();
        var documentsAdded = new List<DocumentRef>();
        var documentsMoved = new List<DocumentRef>();
        var documentsRemoved = new List<DocumentRef>();

        // ---- folders: moved or renamed first, then new ----------------------
        // Gone: its directory was seen, and its parent was listed without it. A
        // folder whose directory was never seen is not written yet.
        var missingFolders = ProjectFolders.All(manifest)
            .Where(f => scan.IsGone(ProjectFolders.PathOf(manifest, f), seen, isFile: false))
            .ToList();

        // A directory renamed to its convention takes everything below it
        // along, so paths listed before the rename are read through it.
        var renamed = new List<(string From, string To)>();
        string Current(string path)
        {
            foreach (var (from, to) in renamed)
            {
                if (Paths.Equals(path, from)) path = to;
                else if (path.StartsWith(from + "/", StringComparison.OrdinalIgnoreCase)) path = to + path[from.Length..];
            }
            return path;
        }
        // Give a directory the name its folder derives. False, changing
        // nothing, when it cannot be had.
        bool Conformed(string dir, string wanted)
        {
            if (!CanTake(project, dir, wanted)) return false;
            if (!Paths.Equals(Conform(project, dir, wanted), wanted)) return false;
            if (dir != wanted) renamed.Add((dir, wanted));
            return true;
        }

        foreach (var listed in scan.Directories.OrderBy(Depth).ToList())
        {
            if (seen.Contains(listed)) continue;                       // not new: nothing to take in
            var dir = Current(listed);
            if (FolderAt(manifest, dir, out _)) continue;             // explained (or explained since)
            if (!FolderAt(manifest, Parent(dir), out var parent)) continue;   // under something not ours
            var leaf = Leaf(dir);

            var match = Unique(missingFolders.Where(f => ProjectIo.Slug(f.Name) == ProjectIo.Slug(leaf)))
                ?? Unique(missingFolders.Where(f =>
                    f.ParentId == parent?.Id && HoldsTheSameFiles(project, f, dir)));
            if (match is not null)
            {
                var was = ProjectFolders.PathOf(manifest, match);
                var (oldParent, oldName) = (match.ParentId, match.Name);
                match.ParentId = parent?.Id;
                if (ProjectIo.Slug(match.Name) != ProjectIo.Slug(leaf)) match.Name = leaf;
                var now = ProjectFolders.PathOf(manifest, match);
                if (!Conformed(dir, now))
                {
                    (match.ParentId, match.Name) = (oldParent, oldName);
                    continue;
                }
                missingFolders.Remove(match);
                ProjectIo.RepathUnder(manifest, was, now);
                foldersMoved.Add(match);
                continue;
            }

            var added = ProjectFolders.Add(manifest, leaf, parent);
            if (!Conformed(dir, ProjectFolders.PathOf(manifest, added)))
            {
                ProjectFolders.Remove(manifest, added);
                continue;
            }
            foldersAdded.Add(added);
        }

        // ---- documents: moved first, then new, then gone -------------------
        var recorded = manifest.Documents.Select(d => d.Path)
            .Concat((manifest.Sheets ?? []).Select(s => s.Path))
            .ToHashSet(Paths);
        // Gone: its file was seen at the recorded path and its directory was
        // listed without it. A recorded path never seen is a re-file the save
        // has not carried out.
        var missingDocuments = manifest.Documents
            .Where(d => d.Path.Length > 0 && scan.IsGone(d.Path, seen, isFile: true))
            .ToList();

        // New: not recorded, and not seen — judged by where it was found, then
        // read through the renames above. A file seen and not recorded was
        // removed from the project and kept on disk, and stays out.
        var arrived = new List<(string File, ProjectFolder? Folder)>();
        foreach (var listed in scan.Files)
        {
            if (seen.Contains(listed)) continue;
            var file = Current(listed);
            if (recorded.Contains(file)) continue;
            var dir = Parent(file);
            ProjectFolder? folder = null;
            if (!IsLooseDocumentDirectory(dir) && !FolderAt(manifest, dir, out folder)) continue;
            arrived.Add((file, folder));
        }

        foreach (var (file, folder) in arrived)
        {
            var named = Leaf(file);
            if (Unique(missingDocuments.Where(d => Paths.Equals(Leaf(d.Path), named))) is { } moved
                && arrived.Count(a => Paths.Equals(Leaf(a.File), named)) == 1)
            {
                missingDocuments.Remove(moved);
                moved.Path = file;
                moved.FolderId = folder?.Id;
                documentsMoved.Add(moved);
                continue;
            }

            if (Readable(project, file, baseline) is not { } doc) continue;
            var reference = new DocumentRef
            {
                Name = named[..^DocumentSuffix.Length],
                Path = file,
                FolderId = folder?.Id,
                Frames = doc.Scene.FrameCount,
                Fps = doc.Scene.Fps,
            };
            manifest.Documents.Add(reference);
            documentsAdded.Add(reference);
        }

        foreach (var gone in missingDocuments)
        {
            ProjectIo.DetachDocument(project, gone);
            documentsRemoved.Add(gone);
        }

        // ---- folders that are gone, outermost first ------------------------
        var foldersRemoved = new List<ProjectFolder>();
        foreach (var gone in missingFolders.OrderBy(f => Depth(ProjectFolders.PathOf(manifest, f))))
        {
            if (!ProjectFolders.All(manifest).Contains(gone)) continue;   // went with its parent
            var inside = ProjectFolders.Descendants(manifest, gone).Prepend(gone).ToList();
            // Anything still in it was moved out on disk (or never written):
            // it stays in the project, at the root, rather than going with it.
            foreach (var orphan in ProjectFolders.Remove(manifest, gone)) orphan.FolderId = null;
            foldersRemoved.AddRange(inside);
        }

        // What is there now is what the next sync compares against — except a
        // file that would not read, which stays unseen so a change to it is
        // looked at again.
        var after = Scan.Of(project);
        seen.Clear();
        foreach (var dir in after.Directories) seen.Add(dir);
        foreach (var file in after.Files)
        {
            if (!baseline.Unreadable.ContainsKey(file)) seen.Add(file);
        }
        foreach (var stale in baseline.Unreadable.Keys.Where(k => !after.Files.Contains(k)).ToList())
        {
            baseline.Unreadable.Remove(stale);
        }

        return new DiskSyncReport(
            foldersAdded, foldersMoved, foldersRemoved, documentsAdded, documentsMoved, documentsRemoved);
    }

    // ---- the disk, as the artist's part of it ------------------------------

    /// <summary>
    /// One listing of the artist's part of the project: its directories, its
    /// <c>.lightbox.json</c> files, and which directories listed.
    /// </summary>
    /// <remarks>
    /// Walked by hand rather than with <c>AllDirectories</c> so a project kept in
    /// git, or one with a deep <c>.autosave</c>, never pays for the parts this
    /// skips — the watcher runs this on every write. Junctions and links are not
    /// followed: a directory reached through one is somewhere else, and an
    /// import there would rename and delete outside the project.
    /// </remarks>
    private sealed class Scan
    {
        public HashSet<string> Directories { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Files { get; } = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _listed = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<string> _failed = [];

        public bool RootUnreadable => !_listed.Contains("");

        public static Scan Of(Project project)
        {
            var scan = new Scan();
            var pending = new Stack<string>([""]);
            while (pending.TryPop(out var at))
            {
                if (!scan.List(project, at, out var children, out var files)) continue;
                foreach (var file in files) scan.Files.Add(file);
                foreach (var child in children)
                {
                    if (!IsArtists(child)) continue;
                    scan.Directories.Add(child);
                    pending.Push(child);
                }
            }
            foreach (var loose in new[] { ProjectIo.DocumentsDir, ProjectIo.LegacyDocumentsDir })
            {
                if (!Directory.Exists(Full(project, loose))) continue;
                if (scan.List(project, loose, out _, out var files))
                {
                    foreach (var file in files) scan.Files.Add(file);
                }
            }
            return scan;
        }

        private bool List(Project project, string at, out List<string> children, out List<string> files)
        {
            children = [];
            files = [];
            try
            {
                var full = Full(project, at);
                foreach (var child in new DirectoryInfo(full).EnumerateDirectories())
                {
                    if ((child.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    children.Add(Relative(project, child.FullName));
                }
                files.AddRange(Directory.EnumerateFiles(full, "*" + DocumentSuffix).Select(f => Relative(project, f)));
                _listed.Add(at);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                       or System.Security.SecurityException)
            {
                _failed.Add(at);
                return false;
            }
        }

        /// <summary>
        /// Seen before, and absent from a directory listed now: a deletion. A
        /// path under a directory that would not list is unknown, not gone.
        /// </summary>
        public bool IsGone(string path, ISet<string> seen, bool isFile)
        {
            if (!seen.Contains(path)) return false;
            if (isFile ? Files.Contains(path) : Directories.Contains(path)) return false;
            if (_failed.Any(f => f.Length == 0 || Paths.Equals(path, f)
                                 || path.StartsWith(f + "/", StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }
            // The nearest ancestor still there must have been listed: its
            // listing is the evidence the path is not.
            var ancestor = Parent(path);
            while (ancestor.Length > 0 && !_listed.Contains(ancestor)) ancestor = Parent(ancestor);
            return _listed.Contains(ancestor);
        }
    }

    private static bool IsArtists(string relative)
    {
        if (relative.Length == 0) return true;
        var parts = relative.Split('/');
        return !ProjectIo.SystemFolders.Contains(parts[0]) && !parts.Any(p => p.StartsWith('.'));
    }

    private static bool IsLooseDocumentDirectory(string relative) =>
        relative.Length == 0
        || Paths.Equals(relative, ProjectIo.DocumentsDir)
        || Paths.Equals(relative, ProjectIo.LegacyDocumentsDir);

    /// <summary>The folder a directory stands for; true with null for the root.</summary>
    private static bool FolderAt(ProjectManifest manifest, string relative, out ProjectFolder? folder)
    {
        folder = null;
        if (relative.Length == 0) return true;
        folder = ProjectFolders.All(manifest)
            .FirstOrDefault(f => Paths.Equals(ProjectFolders.PathOf(manifest, f), relative));
        return folder is not null;
    }

    /// <summary>
    /// Whether a directory holds a file named like one of a missing folder's
    /// documents — the evidence that it is that folder renamed.
    /// </summary>
    private static bool HoldsTheSameFiles(Project project, ProjectFolder folder, string dir)
    {
        var mine = ProjectFolders.DocumentsIn(project.Manifest, folder).Select(d => Leaf(d.Path)).ToHashSet(Paths);
        if (mine.Count == 0) return false;
        try
        {
            return Directory.EnumerateFiles(Full(project, dir)).Any(f => mine.Contains(Path.GetFileName(f)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Whether a directory can be given the path its folder derives: not one of
    /// Lightbox's own (<c>_references</c> slugs to <c>references</c>), and not
    /// taken by something else already there.
    /// </summary>
    /// <remarks>
    /// The sensitivity review, 2026-12-18: a folder made as <c>Unassigned
    /// Documents</c> slugged onto Lightbox's store of loose drawings, and its
    /// row — empty to look at — could delete every one of them without a prompt.
    /// </remarks>
    private static bool CanTake(Project project, string dir, string wanted)
    {
        if (!IsArtists(wanted)) return false;
        if (Paths.Equals(dir, wanted)) return true;
        if (ProjectIo.ResolveInProject(project, wanted) is not { } full) return false;
        return !Directory.Exists(full) && !File.Exists(full);
    }

    /// <summary>
    /// Rename a directory to the path its folder derives, so the next save has
    /// nothing to fix. Returns the path the folder's contents are now under.
    /// </summary>
    private static string Conform(Project project, string dir, string wanted)
    {
        if (dir == wanted) return wanted;
        if (Paths.Equals(dir, wanted))
        {
            // Case only: on Windows and macOS a direct rename is a no-op, so
            // it goes through a temporary name — and comes back if the second
            // step is refused, rather than stranding the contents under it.
            var temp = $"{wanted}.renaming-{Guid.NewGuid():N}";
            if (!ProjectIo.MoveInProject(project, dir, temp)) return dir;
            if (ProjectIo.MoveInProject(project, temp, wanted)) return wanted;
            return ProjectIo.MoveInProject(project, temp, dir) ? dir : temp;
        }
        return ProjectIo.MoveInProject(project, dir, wanted) ? wanted : dir;
    }

    /// <summary>
    /// The drawing in a file that appeared, or null when it is not one — or not
    /// one yet, still being copied in. Never throws: any file can appear in a
    /// project folder, and the watcher reads it without the artist asking.
    /// </summary>
    /// <remarks>
    /// The sensitivity review, 2026-12-18: a four-byte gzip header threw
    /// <see cref="InvalidDataException"/> past every catch to the crash
    /// reporter, taking every open tab with it, and again on every watcher event
    /// after a restart. A failure is remembered by the file's length and time,
    /// so the same broken file is not parsed on every save's burst of events.
    /// </remarks>
    private static Documents.Doc? Readable(Project project, string relative, DiskBaseline baseline)
    {
        FileInfo info;
        (long, DateTime) stamp;
        try
        {
            info = new FileInfo(Full(project, relative));
            stamp = (info.Length, info.LastWriteTimeUtc);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        if (baseline.Unreadable.TryGetValue(relative, out var failed) && failed == stamp) return null;
        if (info.Length > LargestImport)
        {
            baseline.Unreadable[relative] = stamp;
            return null;
        }
        try
        {
            var doc = DocJson.Load(info.FullName);
            baseline.Unreadable.Remove(relative);
            return doc;
        }
        catch (Exception)
        {
            // Every failure, not a list of them: the list is what missed
            // InvalidDataException. What would not read is not a drawing yet.
            baseline.Unreadable[relative] = stamp;
            return null;
        }
    }

    private static T? Unique<T>(IEnumerable<T> candidates) where T : class
    {
        using var e = candidates.GetEnumerator();
        if (!e.MoveNext()) return null;
        var first = e.Current;
        return e.MoveNext() ? null : first;
    }

    private static string Full(Project project, string relative) =>
        Path.Combine(project.Root, relative.Replace('/', Path.DirectorySeparatorChar));

    private static string Relative(Project project, string full)
    {
        var relative = Path.GetRelativePath(project.Root, full).Replace('\\', '/');
        return relative == "." ? "" : relative;
    }

    private static string Parent(string relative)
    {
        var cut = relative.LastIndexOf('/');
        return cut < 0 ? "" : relative[..cut];
    }

    private static string Leaf(string relative) => relative[(relative.LastIndexOf('/') + 1)..];

    private static int Depth(string relative) => relative.Count(c => c == '/');
}
