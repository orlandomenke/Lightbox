using Avalonia.Headless.XUnit;
using Lightbox.App.Docking;
using Lightbox.App.Services;
using Lightbox.App.ViewModels;
using GameLink = Lightbox.Core.Projects.GameLink;
using ProjectManifest = Lightbox.Core.Projects.ProjectManifest;
using Lightbox.Core.Serialization;
using static Lightbox.App.Tests.GameLinkWriteBackTests;
using static Lightbox.Raster.Tests.UnityFixture;

namespace Lightbox.App.Tests;

/// <summary>
/// Linking a Unity project and opening its clips (Q300, step 5 of
/// docs/DESIGN-unity-link.md): the game clips docker, absent until asked for,
/// and a link that lives on the project when there is one and for the session
/// when there is not — reachable in every project type.
/// </summary>
public class GameClipsDockerTests : BrushStateIsolated
{
    private readonly List<string> _cleanup = [];

    // Settings, brushes and workspaces go to temp files (BrushStateIsolated):
    // linking writes the artist's settings, and that must never be the real ones.
    public override void Dispose()
    {
        base.Dispose();
        foreach (var path in _cleanup)
        {
            try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); else File.Delete(path); }
            catch (IOException) { }
        }
    }

    /// <summary>The Hero project with a second clip, Dash, sharing Hero_1's sprite.</summary>
    private static Project HeroWithDash()
    {
        var p = Hero();
        p.Clip("Assets/Hero/Dash.anim", Anim("Dash", 24, true, 3 / 24.0, [new Track("", new Key(0, Atlas, 201), new Key(1 / 24.0, Atlas, 203))]), 2);
        p.Clip("Assets/Villain/Idle.anim", Anim("Idle", 12, true, 1 / 12.0, [new Track("", new Key(0, Atlas, 299))]), 3);
        return p;
    }

    private string ProjectPath()
    {
        var root = Path.Combine(Path.GetTempPath(), $"lightbox-clips-{System.Guid.NewGuid():N}.lbproj");
        _cleanup.Add(root);
        return root;
    }

    // ---- registration ----------------------------------------------------------

    [Fact]
    public void TheDockerIsRegisteredAndAbsentUntilAskedFor()
    {
        Assert.Contains(DockPanels.All, p => p.Id == DockPanelId.GameClips);
        Assert.Equal("Game clips", DockPanels.TitleOf(DockPanelId.GameClips));
        Assert.False(DockLayout.Default().IsVisible(DockPanelId.GameClips));
        Assert.Single(new ShortcutMap().Definitions, d => d.Id == "docker.gameClips");
    }

    [AvaloniaFact]
    public void TheWindowMenuShowsAndHidesIt()
    {
        var vm = new MainViewModel();
        Assert.False(vm.Workspace.GameClipsDockerVisible);
        vm.Workspace.GameClipsDockerVisible = true;
        Assert.True(vm.Workspace.GameClipsDockerVisible);
        vm.ToggleGameClipsDockerCommand.Execute(null);
        Assert.False(vm.Workspace.GameClipsDockerVisible);
    }

    // ---- the link ----------------------------------------------------------------

    [Fact]
    public void AProjectThatNeverLinkedAGameWritesNoKey()
    {
        var json = System.Text.Json.JsonSerializer.Serialize(new ProjectManifest(), DocJson.Options);
        Assert.DoesNotContain("gameLink", json, StringComparison.OrdinalIgnoreCase);

        var linked = new ProjectManifest { GameLink = new GameLink() };
        var back = System.Text.Json.JsonSerializer.Deserialize<ProjectManifest>(
            System.Text.Json.JsonSerializer.Serialize(linked, DocJson.Options), DocJson.Options)!;
        Assert.Equal("unity", back.GameLink!.Engine);
    }

    [Fact]
    public void KeysANewerBuildWroteSurviveThisOnesSave()
    {
        // Q304: an older build must not drop what it does not know — at the top
        // of the project file, and inside the game link.
        const string newer = """{"name":"P","futureThing":{"a":1},"gameLink":{"engine":"unity","futureKey":true}}""";
        var manifest = System.Text.Json.JsonSerializer.Deserialize<ProjectManifest>(newer, DocJson.Options)!;
        var again = System.Text.Json.JsonSerializer.Serialize(manifest, DocJson.Options);
        Assert.Contains("\"futureThing\"", again);
        Assert.Contains("\"futureKey\"", again);
    }

    [AvaloniaFact]
    public async Task LinkingAFolderListsItsClipsByFolder()
    {
        using var p = HeroWithDash();
        var vm = new MainViewModel();

        await vm.GameClips.Link(p.Root);

        Assert.Equal(["Assets/Hero", "Assets/Villain"], vm.GameClips.Groups.Select(g => g.Folder));
        var hero = vm.GameClips.Groups[0].Clips;
        Assert.Equal(["Dash", "Run"], hero.Select(c => c.Name));
        var dash = hero.Single(c => c.Name == "Dash");
        Assert.Equal("3 frames · 24 fps", dash.Detail);
        // Dash and Run both show Hero_1: each says the sheet is shared.
        Assert.Contains("Run", dash.Shared);
        Assert.Null(vm.GameClips.Groups[1].Clips.Single().Shared);
    }

    [AvaloniaFact]
    public async Task AFolderThatIsNotAUnityProjectIsSaidSoAndNothingIsLinked()
    {
        var vm = new MainViewModel();
        var empty = Path.Combine(Path.GetTempPath(), "lightbox-notunity-" + System.Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(empty);
        _cleanup.Add(empty);

        await vm.GameClips.Link(empty);

        Assert.Empty(vm.GameClips.Groups);
        Assert.Contains("not a Unity project", vm.GameClips.Status);
        Assert.Null(vm.GameLinkRoot);
    }

    [AvaloniaFact]
    public async Task WithoutAProjectTheLinkLastsTheSession()
    {
        using var p = HeroWithDash();
        var vm = new MainViewModel();

        await vm.GameClips.Link(p.Root);

        Assert.Equal(p.Root, vm.GameLinkRoot);
        Assert.False(vm.GameClips.SavedOnProject);
    }

    [AvaloniaFact]
    public async Task WithAProjectOpenTheLinkIsSavedOnIt()
    {
        using var p = HeroWithDash();
        var path = ProjectPath();
        var vm = new MainViewModel();
        vm.NewProject(path, "Game");

        await vm.GameClips.Link(p.Root);
        vm.SaveProject();

        Assert.True(vm.GameClips.SavedOnProject);
        var reopened = new MainViewModel();
        reopened.OpenProject(path);
        // The project says it draws for a Unity game; the folder is this machine's (Q302).
        Assert.NotNull(reopened.ProjectDocker.Project!.Manifest.GameLink);
        Assert.Equal(p.Root, reopened.GameLinkRoot);
        var file = File.ReadAllText(Directory.GetFiles(path, "*.json").First(f => !f.Contains("documents")));
        Assert.DoesNotContain(p.Root.Replace("\\", "\\\\"), file);
        Assert.DoesNotContain(Path.GetFileName(p.Root), file);
    }

    [AvaloniaFact]
    public async Task LinkingNeverSavesTheArtistsOtherWork()
    {
        using var p = HeroWithDash();
        var vm = new MainViewModel();
        vm.NewProject(ProjectPath(), "Game");
        var dirtyBefore = vm.ProjectDocker.Dirty.Count;

        await vm.GameClips.Link(p.Root);

        Assert.Equal(dirtyBefore, vm.ProjectDocker.Dirty.Count);
    }

    [AvaloniaFact]
    public async Task AProjectMadeOnAnotherComputerAsksForTheGameHere()
    {
        using var p = HeroWithDash();
        var path = ProjectPath();
        var vm = new MainViewModel();
        vm.NewProject(path, "Game");
        await vm.GameClips.Link(p.Root);
        vm.SaveProject();
        vm.Settings.GameLinks = null;   // as on a teammate's machine

        var elsewhere = new MainViewModel();
        elsewhere.Settings.GameLinks = null;
        elsewhere.OpenProject(path);
        await elsewhere.GameClips.EnsureScanned();

        Assert.True(elsewhere.GameLinkMissingHere);
        Assert.Null(elsewhere.GameLinkRoot);
        Assert.Contains("not linked on this computer", elsewhere.GameClips.Status);
    }

    [Theory]
    [InlineData(@"\\attacker-host\share")]
    [InlineData("//attacker-host/share")]
    [InlineData(@"\\?\C:\Games")]
    [InlineData(@"\\attacker-host@80\x")]
    [InlineData("Games/Hero")]
    public void ANetworkDeviceOrRelativeFolderIsRefusedFromTheStringAlone(string folder)
    {
        Assert.NotNull(GameFolder.Problem(folder));
    }

    [AvaloniaFact]
    public async Task LinkingANetworkShareIsRefusedBeforeAnythingLooksAtIt()
    {
        var vm = new MainViewModel();
        await vm.GameClips.Link(@"\\attacker-host\share");

        Assert.Contains("network", vm.GameClips.Status);
        Assert.Null(vm.GameLinkRoot);
        Assert.Empty(vm.GameClips.Groups);
    }

    [AvaloniaFact]
    public async Task AProjectWithALinkListsItsClipsWhenTheDockerIsShown()
    {
        using var p = HeroWithDash();
        var path = ProjectPath();
        var vm = new MainViewModel();
        vm.NewProject(path, "Game");
        await vm.GameClips.Link(p.Root);

        var reopened = new MainViewModel();
        reopened.OpenProject(path);
        Assert.Empty(reopened.GameClips.Groups);
        await reopened.GameClips.EnsureScanned();

        Assert.Equal(2, reopened.GameClips.Groups.Count);
        Assert.Equal(p.Root, reopened.GameClips.Root);
        Assert.True(reopened.GameClips.SavedOnProject);
    }

    [AvaloniaFact]
    public async Task AnotherProjectIsAnotherGameAndTheOldListGoes()
    {
        // Project A's game must not turn up as project B's, nor stay listed
        // where its clips could be opened into B.
        using var p = HeroWithDash();
        var vm = new MainViewModel();
        vm.NewProject(ProjectPath(), "A");
        await vm.GameClips.Link(p.Root);
        Assert.NotEmpty(vm.GameClips.Groups);

        vm.NewProject(ProjectPath(), "B");
        await vm.GameClips.EnsureScanned();

        Assert.Null(vm.GameLinkRoot);
        Assert.Empty(vm.GameClips.Groups);
        Assert.Null(vm.GameClips.Root);
        await vm.GameClips.OpenSelected();
        Assert.Empty(vm.ProjectDocker.Project!.Manifest.Documents);
    }

    [AvaloniaFact]
    public async Task TwoClipsWithOneNameBecomeTwoDocumentsWithTwoNames()
    {
        using var p = HeroWithDash();
        p.Clip("Assets/Villain/Run.anim", Anim("Run", 12, true, 1 / 12.0, [new Track("", new Key(0, Atlas, 299))]), 4);
        var vm = new MainViewModel();
        vm.NewProject(ProjectPath(), "Game");
        await vm.GameClips.Link(p.Root);
        foreach (var c in vm.GameClips.Groups.SelectMany(g => g.Clips).Where(c => c.Name == "Run")) c.IsSelected = true;

        await vm.GameClips.OpenSelected();

        var names = vm.ProjectDocker.Project!.Manifest.Documents.Select(d => d.Name).Order().ToList();
        Assert.Equal(["Run", "Run 2"], names);
        Assert.Equal(2, vm.ProjectDocker.Project.Manifest.Documents.Select(d => d.Path).Distinct().Count());
    }

    // ---- opening -------------------------------------------------------------------

    [AvaloniaFact]
    public async Task OpeningSelectedClipsOpensEachAsADocumentNamedAfterTheClip()
    {
        using var p = HeroWithDash();
        var vm = new MainViewModel();
        await vm.GameClips.Link(p.Root);
        foreach (var c in vm.GameClips.Groups[0].Clips) c.IsSelected = true;

        await vm.GameClips.OpenSelected();

        Assert.Equal(["Dash", "Run"], vm.Tabs.Select(t => t.Title).Order());
        Assert.All(vm.Tabs, t => Assert.NotNull(t.Doc.GameSource));
        Assert.Equal("Assets/Hero/Run.anim", vm.Tabs.Single(t => t.Title == "Run").Doc.GameSource!.Clip);
        Assert.All(vm.GameClips.Groups.SelectMany(g => g.Clips), c => Assert.False(c.IsSelected));
    }

    [AvaloniaFact]
    public async Task InAProjectAnOpenedClipIsAddedToTheProject()
    {
        using var p = HeroWithDash();
        var path = ProjectPath();
        var vm = new MainViewModel();
        vm.NewProject(path, "Game");
        await vm.GameClips.Link(p.Root);
        vm.GameClips.Groups[0].Clips.Single(c => c.Name == "Run").IsSelected = true;

        await vm.GameClips.OpenSelected();

        var reference = Assert.Single(vm.ProjectDocker.Project!.Manifest.Documents, d => d.Name == "Run");
        Assert.Equal(reference.Id, vm.ActiveTab!.Source?.Id);
        Assert.NotNull(vm.Doc.GameSource);
    }

    [AvaloniaFact]
    public async Task AClipThatCannotOpenIsNamedRatherThanFailingSilently()
    {
        using var p = HeroWithDash();
        var vm = new MainViewModel();
        await vm.GameClips.Link(p.Root);
        foreach (var c in vm.GameClips.Groups.SelectMany(g => g.Clips)) c.IsSelected = true;
        File.Delete(Path.Combine(p.Root, "Assets/Hero.png"));   // gone since the scan

        await vm.GameClips.OpenSelected();

        Assert.Empty(vm.Tabs);
        Assert.Contains("Run", vm.GameClips.Status);
    }

    [AvaloniaFact]
    public async Task TheWriteBackDialogIsGivenTheLinkedFolder()
    {
        using var p = HeroWithDash();
        var vm = new MainViewModel();
        await vm.GameClips.Link(p.Root);
        vm.GameClips.Groups[0].Clips.Single(c => c.Name == "Run").IsSelected = true;
        await vm.GameClips.OpenSelected();

        Assert.True(vm.CanWriteBackToGame);
        Assert.Equal(p.Root, vm.GameLinkRoot);
    }
}
