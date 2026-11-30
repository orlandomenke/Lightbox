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
