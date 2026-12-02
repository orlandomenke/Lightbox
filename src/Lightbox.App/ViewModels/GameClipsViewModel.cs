using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Lightbox.App.Services;
using Lightbox.Core.Documents;
using Lightbox.Core.Projects;
using Lightbox.Import.Unity;

namespace Lightbox.App.ViewModels;

/// <summary>One clip in the game clips docker.</summary>
public sealed partial class GameClipRow : ObservableObject
{
    public required UnityClipEntry Entry { get; init; }
    public required string Name { get; init; }

    /// <summary>"12 frames · 12 fps".</summary>
    public required string Detail { get; init; }

    /// <summary>The other clips that show one of its sprites, or null — they change together.</summary>
    public string? Shared { get; init; }

    [ObservableProperty]
    private bool _isSelected;
}

/// <summary>A folder of clips — a character, usually; a browsing aid that decides nothing.</summary>
public sealed class GameClipGroup
{
    public required string Folder { get; init; }
    public required IReadOnlyList<GameClipRow> Clips { get; init; }
}

/// <summary>
/// The game clips docker (Q300, step 5 of docs/DESIGN-unity-link.md): link a
/// Unity project, see its sprite clips by folder, open the chosen ones as
/// documents to redraw.
/// </summary>
/// <remarks>
/// <para>
/// <b>The link is reachable in every project type.</b> With a project open it
/// is saved on the project's manifest (<see cref="ProjectManifest.GameLink"/>),
/// so reopening the project finds the game again; without one it lasts the
/// session. A project decides only that it is remembered.
/// </para>
/// <para>
/// <b>Scanning and opening run off the UI thread</b> — a real project has
/// thousands of Unity files and a clip can take seconds to open — and the
/// results are applied when the work comes back.
/// </para>
/// <para>
/// <b>Each clip opens as its own document</b>, named after the clip: in the
/// project when there is one, as a tab when there is not. One clip per
/// document keeps write-back one-to-one.
/// </para>
/// </remarks>
public sealed partial class GameClipsViewModel : ObservableObject
{
    private readonly MainViewModel _host;
    private UnityProjectIndex? _index;
    internal UnityProjectIndex? Index => _index;

    public GameClipsViewModel(MainViewModel host)
    {
        _host = host;
        // Another project is another game, or none: what is listed belongs to
        // the old one, so it goes at once, and the new link is read.
        host.ProjectDocker.PropertyChanged += async (_, e) =>
        {
            if (e.PropertyName != nameof(ProjectViewModel.Project)) return;
            Forget();
            await EnsureScanned();
        };
    }

    private const string Unlinked = "No game project is linked. Link the Unity project whose clips you are redrawing.";
    private const string LinkHere = "This project draws for a Unity game, but its folder is not linked on this computer. Link your copy of the game.";

    /// <summary>Bumped by anything that makes a scan in flight answer the wrong question.</summary>
    private int _generation;

    /// <summary>Drops the listed game: its clips, its index, its folder.</summary>
    private void Forget()
    {
        _generation++;
        _index = null;
        Root = null;
        SavedOnProject = false;
        Groups.Clear();
        Status = _host.GameLinkMissingHere ? LinkHere : Unlinked;
    }

    public ObservableCollection<GameClipGroup> Groups { get; } = [];

    /// <summary>What the docker says under its list: what was found, what went wrong.</summary>
    [ObservableProperty]
    private string _status = Unlinked;

    /// <summary>The linked folder, for the header.</summary>
    [ObservableProperty]
    private string? _root;

    /// <summary>The link is on the open project rather than for this session only.</summary>
    [ObservableProperty]
    private bool _savedOnProject;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRescan))]
    private bool _busy;

    /// <summary>There is a folder to read again, and nothing is reading.</summary>
    public bool CanRescan => Root is not null && !Busy;

    partial void OnRootChanged(string? value) => OnPropertyChanged(nameof(CanRescan));

    /// <summary>
    /// Links <paramref name="root"/> and lists its clips. A folder that is not a
    /// Unity project is said so and links nothing.
    /// </summary>
    public Task Link(string root) => Link(root, remember: true);

    /// <param name="remember">
    /// Save it as the link. Only the artist's own Link does; a rescan or the
    /// docker being shown reads what is linked and changes nothing.
    /// </param>
    private async Task Link(string root, bool remember)
    {
        if (Busy) return;   // one scan or open at a time: each would pull the list from under the other
        root = root.Trim();
        // Asked from the string before any file-system call: merely looking at
        // a network path can send the artist's credentials out (Q303).
        if (GameFolder.Problem(root) is { } refused)
        {
            Status = refused;
            return;
        }
        if (!Directory.Exists(root) || !UnityProjectScanner.LooksLikeUnityProject(root))
        {
            Status = $"{root} is not a Unity project — it has no Assets folder and ProjectSettings/ProjectVersion.txt. Choose the game's own folder.";
            return;
        }
        var generation = ++_generation;
        var project = _host.ProjectDocker.Project;
        Busy = true;
        Status = "Reading the game project…";
        try
        {
            var index = await Task.Run(() => UnityProjectScanner.Scan(root));
            // A project opened or closed while reading: this answer is for the
            // old one, and must not be listed or saved onto the new.
            if (generation != _generation || !ReferenceEquals(project, _host.ProjectDocker.Project)) return;
            _index = index;
            Root = root;
            SavedOnProject = remember ? _host.SetGameLinkRoot(root) : _host.ProjectDocker.Project is not null;
            Fill(index);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException
                                      or ArgumentException or InvalidDataException or System.Text.Json.JsonException)
        {
            if (generation == _generation) Status = $"The game project could not be read: {e.Message}";
        }
        finally
        {
            Busy = false;
        }
    }

    /// <summary>
    /// Lists the linked game's clips when the docker is shown: read once, and
    /// again when the link now names another folder — a project opened since,
    /// with a game of its own.
    /// </summary>
    public async Task EnsureScanned()
    {
        if (Busy) return;
        if (_host.GameLinkRoot is not { Length: > 0 } root)
        {
            if (_index is not null || _host.GameLinkMissingHere) Forget();   // the link is gone; so is its list
            return;
        }
        if (_index is not null && string.Equals(root, Root, StringComparison.OrdinalIgnoreCase)) return;
        await Link(root, remember: false);
    }

    /// <summary>Reads the linked game again — after clips were added or a sheet re-cut in Unity.</summary>
    public async Task Rescan()
    {
        if (Root is { } root) await Link(root, remember: false);
    }

    private void Fill(UnityProjectIndex index)
    {
        Groups.Clear();
        foreach (var folder in index.Clips.GroupBy(c => c.Folder).OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
        {
            Groups.Add(new GameClipGroup
            {
                Folder = folder.Key,
                Clips = folder.OrderBy(c => Name(c), StringComparer.OrdinalIgnoreCase).Select(c => Row(index, c)).ToList(),
            });
        }
        var problems = index.Problems.Count == 0 ? "" : $" {index.Problems.Count} could not be read: {string.Join("; ", index.Problems.Take(3).Select(p => $"{p.RelativePath} ({p.Reason})"))}{(index.Problems.Count > 3 ? "…" : "")}.";
        Status = index.Clips.Count == 0
            ? "No sprite clips were found in this project." + problems
            : $"{Count(index.Clips.Count, "sprite clip")} in {Count(Groups.Count, "folder")}. Tick the ones to redraw and open them." + problems;
    }

    internal static string Name(UnityClipEntry c) =>
        string.IsNullOrWhiteSpace(c.Clip.Name) ? Path.GetFileNameWithoutExtension(c.RelativePath) : c.Clip.Name;

    private static GameClipRow Row(UnityProjectIndex index, UnityClipEntry c)
    {
        var fps = c.Clip.SampleRate;
        var frames = Math.Max(1, (int)Math.Round(Math.Max(0, c.Clip.StopTime - c.Clip.StartTime) * fps));
        var others = c.Clip.Tracks.SelectMany(t => t.Keys).Select(k => k.Sprite).OfType<UnitySpriteRef>().Distinct()
            .SelectMany(index.ClipsUsing)
            .Where(p => !string.Equals(p, c.RelativePath, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(p => Path.GetFileNameWithoutExtension(p))
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();
        return new GameClipRow
        {
            Entry = c,
            Name = Name(c),
            Detail = FormattableString.Invariant($"{Count(frames, "frame")} · {fps:0.##} fps"),
            Shared = others.Count == 0 ? null : $"Shares sprites with {string.Join(", ", others.Take(4))}{(others.Count > 4 ? $" and {others.Count - 4} more" : "")}",
        };
    }

    private static string Count(int n, string noun) => n == 1 ? $"1 {noun}" : $"{n} {noun}s";

    /// <summary>Opens every selected clip as a document, and says which could not open.</summary>
    public async Task OpenSelected()
    {
        if (_index is not { } index || Busy) return;
        if (!string.Equals(_host.GameLinkRoot, Root, StringComparison.OrdinalIgnoreCase))
        {
            // Never open one game's clips under another's link.
            Status = "The linked game has changed since this list was read. Rescan first.";
            return;
        }
        var chosen = Groups.SelectMany(g => g.Clips).Where(c => c.IsSelected).ToList();
        if (chosen.Count == 0)
        {
            Status = "Tick the clips to open first.";
            return;
        }
        Busy = true;
        Status = chosen.Count == 1 ? $"Opening {chosen[0].Name}…" : $"Opening {chosen.Count} clips…";
        var opened = new List<string>();
        var failed = new List<string>();
        var notes = new List<string>();
        try
        {
            foreach (var row in chosen)
            {
                try
                {
                    var noted = await OpenClip(index, row.Entry, row.Name);
                    opened.Add(row.Name);
                    notes.AddRange(noted.Take(2).Select(n => $"{row.Name}: {n}"));
                    row.IsSelected = false;
                }
                catch (Exception e) when (e is FormatException or IOException or UnauthorizedAccessException
                                              or ArgumentException or InvalidOperationException)
                {
                    // One clip that will not open is named; the rest still open.
                    failed.Add($"{row.Name} ({e.Message})");
                }
            }
        }
        finally
        {
            Busy = false;
        }
        var said = new List<string>();
        if (opened.Count > 0) said.Add($"Opened {string.Join(", ", opened)}.");
        if (failed.Count > 0) said.Add($"Could not open {string.Join("; ", failed)}.");
        said.AddRange(notes.Take(4));
        Status = string.Join(" ", said);
    }

    /// <summary>
    /// Opens one clip of <paramref name="index"/> as a document — the docker's
    /// path and the agent's alike (open_game_clip). Throws what the import
    /// throws; returns what it noted.
    /// </summary>
    internal async Task<IReadOnlyList<string>> OpenClip(UnityProjectIndex index, UnityClipEntry entry, string name)
    {
        var generation = _generation;
        var project = _host.ProjectDocker.Project;
        var result = await Task.Run(() => UnityClipImport.Open(index, entry));
        // Another project opened while the clip was read: it is another game,
        // and one game's clip must never be added to the other's project.
        if (generation != _generation || !ReferenceEquals(project, _host.ProjectDocker.Project))
            throw new InvalidOperationException("the project changed while the clip was opening; nothing was added");
        Open(name, result.Document);
        return result.Notes;
    }

    /// <summary>
    /// <i>New game clip</i> (Q315): makes the clip's four files in the linked
    /// game and opens the document that grows it, under the docker's
    /// one-at-a-time gate. The list is read again afterwards, so the new clip shows.
    /// </summary>
    /// <exception cref="GameWriteBackException">Why nothing was made.</exception>
    public async Task<NewGameClipResult> CreateClip(NewGameClipRequest request)
    {
        if (_host.GameLinkRoot is not { } root)
            throw new GameWriteBackException("no game is linked; link the Unity project in the Game clips docker first");
        if (!TryHold()) throw new GameWriteBackException("the game clips docker is busy; try again in a moment");
        NewGameClipResult result;
        var generation = _generation;
        var project = _host.ProjectDocker.Project;
        try
        {
            result = await Task.Run(() => GameClipCreate.Create(root, request));
            // The files are made either way; only the document waits on the project
            // it was made for, and never lands in another one.
            if (generation != _generation || !ReferenceEquals(project, _host.ProjectDocker.Project))
            {
                Status = $"Made {request.Spec.Name} in {request.Folder}, but the project changed meanwhile, so no document was opened. Its grid lives on that document: make another clip to grow one.";
                return result;
            }
            Open(request.Spec.Name, result.Doc);
        }
        finally
        {
            Release();
        }
        Status = $"Made {request.Spec.Name} in {request.Folder}. Draw its frames, then File ▸ Write back to game.";
        _ = Rescan();
        return result;
    }

    /// <summary>
    /// Holds the docker's one-at-a-time gate for an operation that is not the
    /// docker's own — an agent opening a clip — so neither pulls the list from
    /// under the other. False when something is already running.
    /// </summary>
    internal bool TryHold()
    {
        if (Busy) return false;
        Busy = true;
        _heldGeneration = _generation;
        return true;
    }

    private int _heldGeneration;

    /// <summary>
    /// Lets go of the gate — and reads the link again if a project opened while
    /// it was held, since that project's scan was turned away by the gate.
    /// </summary>
    internal void Release()
    {
        Busy = false;
        if (_generation != _heldGeneration) _ = EnsureScanned();
    }

    /// <summary>Into the open project as a document of its own, or as a tab without one.</summary>
    private void Open(string name, Doc doc)
    {
        if (_host.ProjectDocker.Project is { } project)
        {
            // Two characters can both have an Idle; the second becomes "Idle 2"
            // rather than a second document of the same name.
            var taken = project.Manifest.Documents.Select(d => d.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var unique = name;
            for (var n = 2; taken.Contains(unique); n++) unique = $"{name} {n}";
            var reference = ProjectIo.AddDocument(project, unique, doc);
            _host.ProjectDocker.MarkDirty(reference);
            _host.ProjectDocker.MarkManifestChanged();
            _host.ProjectDocker.Refresh();
            _host.OpenProjectDocument(reference, doc);
            return;
        }
        _host.OpenDocumentTab(doc, null);
        if (_host.ActiveTab is { } tab) tab.Title = name;
    }
}
