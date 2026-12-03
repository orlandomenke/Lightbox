using CommunityToolkit.Mvvm.Input;
using Lightbox.App.Services;

namespace Lightbox.App.ViewModels;

/// <summary>The linked game project (Q300, step 5 of docs/DESIGN-unity-link.md).</summary>
public partial class MainViewModel
{
    private GameClipsViewModel? _gameClips;

    /// <summary>The game folder linked with no project open; lasts the session.</summary>
    private string? _sessionGameRoot;

    /// <summary>The game clips docker's view model — registration only; its commands live on it.</summary>
    public GameClipsViewModel GameClips => _gameClips ??= new GameClipsViewModel(this);

    /// <summary>
    /// The linked game's folder on this machine: the open project's, from the
    /// artist's own settings (Q302), or without a project the one linked this
    /// session. Never a folder <see cref="GameFolder"/> refuses (Q303), and never
    /// a session link inside a project — a project's game is its own.
    /// </summary>
    public string? GameLinkRoot
    {
        get
        {
            var root = ProjectDocker.Project is { } project
                ? Settings.GameLinks?.GetValueOrDefault(project.Manifest.Id)
                : _sessionGameRoot;
            return root is { Length: > 0 } && GameFolder.Problem(root) is null ? root : null;
        }
    }

    /// <summary>The clip a Save is writing back, while it does; null otherwise.</summary>
    public string? WritingToGameClip { get; private set; }

    /// <summary>A Save is writing the game: the canvas is covered and the window takes no edits.</summary>
    public bool IsWritingToGame => WritingToGameClip is not null;

    /// <summary>
    /// The window is covered and takes no edits: a document is being read
    /// (Q229), or a Save is writing the game (Q320).
    /// </summary>
    public bool IsCovered => IsOpeningDocument || IsWritingToGame;

    /// <summary>What the cover says.</summary>
    public string CoverText => IsWritingToGame ? $"Writing back to {WritingToGameClip}…" : $"Opening {OpeningTitle}…";

    /// <summary>
    /// How long a Save's write keeps its cover see-through before showing it
    /// (Q320, owner's choice): input is held off from the first instant, but a
    /// write that finishes sooner does not flash the canvas on every Ctrl+S.
    /// </summary>
    internal static TimeSpan WriteCoverDelay = TimeSpan.FromMilliseconds(200);

    private bool _writeCoverShown;
    private int _writeCoverGeneration;

    /// <summary>
    /// The cover's opacity. It is always hit-testable while <see cref="IsCovered"/>,
    /// so it takes clicks even while see-through; a document opening shows it at
    /// once, as before.
    /// </summary>
    public double CoverOpacity => IsOpeningDocument || _writeCoverShown ? 1.0 : 0.0;

    private async Task ShowWriteCoverLaterAsync(int generation)
    {
        await Task.Delay(WriteCoverDelay);
        if (generation != _writeCoverGeneration || !IsWritingToGame) return;
        _writeCoverShown = true;
        OnPropertyChanged(nameof(CoverOpacity));
    }

    /// <summary>
    /// The game half of the artist's Save (Q320): writes the active document
    /// back into its game when nothing needs a decision. Called after the
    /// document is saved; the caller saves again when the record moved. Only
    /// <c>File ▸ Save</c> and <c>Save as…</c> call this; autosave, recovery and
    /// anything an agent can reach never do.
    /// </summary>
    /// <remarks>
    /// The plan renders the live document on a worker and the scan can take
    /// seconds on a real game, so the window is covered while it runs, as it is
    /// while a document opens: the artist cannot draw, switch or close a tab
    /// (the cover spans the tab strip too) or close the window
    /// (<c>OnWindowClosing</c> cancels), an agent's IPC request is refused, and a
    /// second Save is refused rather than racing the first. An AI reply already
    /// in flight is the one writer not held off, as under Q229's cover.
    /// </remarks>
    /// <param name="options">Test seam for the backup folder; the default otherwise.</param>
    public async Task<GameSaveWriteBack> WriteBackForSaveAsync(GameWriteBackOptions? options = null)
    {
        var doc = Doc;
        if (Tabs.Count == 0 || ActiveTab is not { } tab || doc.GameSource is null) return new GameSaveWriteBack(GameSaveOutcome.NotFromAGame, null);
        if (IsCovered) return new GameSaveWriteBack(GameSaveOutcome.Nothing, null);
        var root = GameLinkRoot;
        SetWritingToGame(System.IO.Path.GetFileNameWithoutExtension(doc.GameSource.Clip));
        GameSaveWriteBack outcome;
        try
        {
            outcome = await Task.Run(() => GameSaveWriteBack.Run(doc, root, options ?? new GameWriteBackOptions()));
        }
        catch
        {
            // Something nobody foresaw, possibly after a texture landed and its
            // record moved: the tab keeps the change mark so the record is saved.
            NoteGameSourceWritten(tab);
            throw;
        }
        finally
        {
            SetWritingToGame(null);
        }
        // A part-way failure still moved the record for what landed.
        if (outcome.Outcome is GameSaveOutcome.Written or GameSaveOutcome.Failed) NoteGameSourceWritten(tab);
        return outcome;
    }

    private void SetWritingToGame(string? clip)
    {
        WritingToGameClip = clip;
        _writeCoverShown = false;
        var generation = ++_writeCoverGeneration;
        if (clip is not null) _ = ShowWriteCoverLaterAsync(generation);
        OnPropertyChanged(nameof(CoverOpacity));
        OnPropertyChanged(nameof(WritingToGameClip));
        OnPropertyChanged(nameof(IsWritingToGame));
        OnPropertyChanged(nameof(IsCovered));
        OnPropertyChanged(nameof(CoverText));
    }

    /// <summary>Adds what the save did to the game to the status line, after the save's own sentence.</summary>
    public void SayGameWriteBack(GameSaveWriteBack outcome)
    {
        if (outcome.Said is not { Length: > 0 } said) return;
        AiStatus = string.IsNullOrEmpty(AiStatus) ? said : $"{AiStatus} {said}";
    }

    /// <summary>
    /// The open project says it draws for a game, but this machine has no folder
    /// for it yet — a project made elsewhere, or settings that were reset.
    /// </summary>
    public bool GameLinkMissingHere => ProjectDocker.Project?.Manifest.GameLink is not null && GameLinkRoot is null;

    /// <summary>
    /// Links <paramref name="root"/>: for the open project on this machine, or
    /// for the session without one. Writes the artist's settings, never a
    /// path into the project (Q302); the project only learns that it draws for
    /// a Unity game, and is marked changed for that — not saved, so a link never
    /// commits unsaved documents.
    /// </summary>
    /// <returns>True when it was remembered for a project.</returns>
    internal bool SetGameLinkRoot(string root)
    {
        if (ProjectDocker.Project is not { } project)
        {
            _sessionGameRoot = root;
            return false;
        }
        if (Settings.GameLinks?.GetValueOrDefault(project.Manifest.Id) != root)
        {
            (Settings.GameLinks ??= [])[project.Manifest.Id] = root;
            Settings.Save();
        }
        if (project.Manifest.GameLink is null)
        {
            project.Manifest.GameLink = new Core.Projects.GameLink();
            ProjectDocker.MarkManifestChanged();
        }
        return true;
    }

    [RelayCommand]
    private void ToggleGameClipsDocker() =>
        Workspace.GameClipsDockerVisible = !Workspace.GameClipsDockerVisible;
}
