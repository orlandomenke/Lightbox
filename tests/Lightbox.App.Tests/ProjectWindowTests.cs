using System.Runtime.CompilerServices;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Lightbox.App.ViewModels;
using Lightbox.App.Views;
using Lightbox.Core.Documents;
using Lightbox.Core.Projects;

namespace Lightbox.App.Tests;

/// <summary>
/// The project window — Q29's second surface, in its own window by Q41.
/// </summary>
/// <remarks>
/// Driven through the view model with no window at all, which is the point of
/// the split: a bulk edit, a filter and a count are all answerable here, and
/// only the dialog needs a person. The one thing the window owns is the
/// multi-selection, handed over by <c>SetSelection</c>.
/// </remarks>
public sealed class ProjectWindowTests(ITestOutputHelper output)
{
    private static (ProjectWindowViewModel Vm, Project P, ProjectFolder Knight,
                    DocumentRef Walk, DocumentRef Idle, DocumentRef Loose) Open(
        Action? changed = null)
    {
        var project = ProjectIo.Create("Production", "/nowhere.lbproj");
        var knight = ProjectFolders.Add(project.Manifest, "Knight");
        var walk = Add(project, "walk", knight);
        var idle = Add(project, "idle", knight);
        var loose = Add(project, "background", null);
        return (new ProjectWindowViewModel(project, changed), project, knight, walk, idle, loose);
    }

    private static DocumentRef Add(Project project, string name, ProjectFolder? folder)
    {
        var doc = DocumentFactory.CreateDoc(64, 64, 12);
        return ProjectIo.AddDocument(project, name, doc, folder);
    }

    // ---- it reads the one tree ------------------------------------------------------

    [Fact]
    public void TheWindowAndTheDockerListTheSameDocuments()
    {
        // Q29's whole point: the hierarchy is Core model code that both surfaces
        // read, so the window cannot grow a second implementation of the tree.
        var (vm, project, _, _, _, _) = Open();
        var docker = new ProjectViewModel(
            () => DocumentFactory.CreateDoc(64, 64, 12), (_, _) => { }, () => { })
        {
            Project = project,
        };

        Assert.Equal(
            docker.Rows.Where(r => r.Animation is not null).Select(r => r.Animation!.Id),
            vm.Rows.Where(r => r.Document is not null).Select(r => r.Document!.Id));
    }

    [Fact]
    public void AFolderIsFollowedByWhatIsInIt()
    {
        var (vm, _, knight, _, _, loose) = Open();

        Assert.Equal(knight.Id, vm.Rows[0].Folder!.Id);
        Assert.True(vm.Rows[0].IsFolder);
        Assert.All(vm.Rows.Skip(1).Take(2), r => Assert.Equal(knight.Id, r.Folder!.Id));
        // A document filed nowhere comes last, unindented.
        Assert.Equal(loose.Id, vm.Rows[^1].Document!.Id);
        Assert.Equal(0, vm.Rows[^1].Indent);
    }

    // ---- bulk edits (Q44: no undo, so each one says what it did) -----------------------

    [Fact]
    public void SettingAStatusOnASelectionChangesEveryDocumentInIt()
    {
        var (vm, _, _, walk, idle, _) = Open();
        vm.SetSelection(vm.Rows.Where(r => r.Document is not null));

        vm.SetStatus(AssetStatus.Ready);

        Assert.Equal(AssetStatus.Ready, walk.Status);
        Assert.Equal(AssetStatus.Ready, idle.Status);
        output.WriteLine(vm.Status);
        Assert.Contains("3 rows", vm.Status);
    }

    [Fact]
    public void AFolderInTheSelectionIsSkippedByAStatusEdit()
    {
        // A folder has no status, and inventing one for it would put a value on
        // a row the model has no field for.
        var (vm, _, knight, _, _, _) = Open();
        vm.SetSelection(vm.Rows);

        vm.SetStatus(AssetStatus.Ready);

        Assert.Contains("3 rows", vm.Status);
        Assert.Equal(3, vm.Rows.Count(r => r.Status == AssetStatus.Ready));
        _ = knight;
    }

    [Fact]
    public void TaggingASelectionTakesFoldersAndDocumentsAlike()
    {
        var (vm, _, knight, walk, _, _) = Open();
        // By id rather than by position: an unarranged folder lists by name, so
        // "the first document" is idle rather than walk.
        vm.SetSelection(vm.Rows.Where(
            r => (r.IsFolder && r.Folder!.Id == knight.Id) || r.Document?.Id == walk.Id));

        vm.TagSelection("hero");

        Assert.Equal(["hero"], knight.Tags);
        Assert.Equal(["hero"], walk.Tags);
        Assert.Contains("2 rows", vm.Status);
    }

    [Fact]
    public void ABulkEditThatChangedNothingSaysSo()
    {
        // Q44 chose no undo on the grounds that the window says what it did —
        // which only holds if it also says when it did nothing.
        var (vm, _, _, _, _, _) = Open();
        vm.SetSelection(vm.Rows.Take(1));
        vm.TagSelection("hero");

        vm.TagSelection("hero");

        Assert.Equal("Nothing changed.", vm.Status);
    }

    [Fact]
    public void AnEditTellsTheOwnerTheProjectMoved()
    {
        // The docker is showing the same manifest, and two surfaces writing one
        // project with neither knowing is the class of bug B61 was.
        var told = 0;
        var (vm, _, _, _, _, _) = Open(changed: () => told++);
        vm.SetSelection(vm.Rows.Where(r => r.Document is not null));

        vm.SetStatus(AssetStatus.Draft);

        Assert.Equal(1, told);
    }

    [Fact]
    public void TheSelectionSurvivesTheRebuildAnEditCauses()
    {
        // Otherwise setting a status would clear the selection and the second
        // bulk edit would act on nothing — which reads as the button being
        // broken rather than as the rows having been replaced.
        var (vm, _, _, _, _, _) = Open();
        vm.SetSelection(vm.Rows.Where(r => r.Document is not null));

        vm.SetStatus(AssetStatus.Draft);
        vm.SetStatus(AssetStatus.Ready);

        Assert.Equal(3, vm.Rows.Count(r => r.Status == AssetStatus.Ready));
    }

    // ---- filters -----------------------------------------------------------------------

    [Fact]
    public void ATagFilterKeepsAFolderOnlyForWhatIsUnderIt()
    {
        var (vm, _, _, walk, _, _) = Open();
        vm.SetSelection([vm.Rows.First(r => r.Document?.Id == walk.Id)]);
        vm.TagSelection("rough");

        vm.TagFilter = "rough";

        Assert.Equal([walk.Id], vm.Rows.Where(r => r.Document is not null).Select(r => r.Document!.Id));
        // The folder stays, because something under it matched — a matching
        // document with no path back to the root reads as a broken tree.
        Assert.Contains(vm.Rows, r => r.IsFolder);
    }

    [Fact]
    public void AFolderTagReachesTheDocumentsUnderItInTheFilterToo()
    {
        // Q31's point at the surface: tagging `characters/` once is how "every
        // character animation" is expressible without listing them.
        var (vm, _, knight, _, _, loose) = Open();
        vm.SetSelection([vm.Rows.First(r => r.Folder?.Id == knight.Id && r.IsFolder)]);
        vm.TagSelection("hero");

        vm.TagFilter = "hero";

        Assert.Equal(2, vm.Rows.Count(r => r.Document is not null));
        Assert.DoesNotContain(vm.Rows, r => r.Document?.Id == loose.Id);
    }

    [Fact]
    public void ClearingAFilterBringsEverythingBack()
    {
        var (vm, _, _, _, _, _) = Open();
        var all = vm.Rows.Count;
        vm.TagFilter = "nothing-is-tagged-this";
        Assert.Empty(vm.Rows);

        vm.ClearTagFilterCommand.Execute(null);

        Assert.Equal(all, vm.Rows.Count);
    }

    [Fact]
    public void TheStatusBoardNarrowsWithTheFilter()
    {
        // Otherwise filtering the tree and then looking at the board would show
        // two different projects.
        var (vm, _, _, walk, _, _) = Open();
        vm.SetSelection(vm.Rows.Where(r => r.Document is not null));
        vm.SetStatus(AssetStatus.Ready);
        vm.SetSelection([vm.Rows.First(r => r.Document?.Id == walk.Id)]);
        vm.TagSelection("rough");

        vm.TagFilter = "rough";

        var ready = vm.Columns.Single(c => c.Status == AssetStatus.Ready);
        Assert.Single(ready.Rows);
    }

    // ---- the status board ----------------------------------------------------------------

    [Fact]
    public void NoStatusIsItsOwnColumnAndComesLast()
    {
        // The distinction DocumentRef.Status exists to keep: a project imported
        // from loose files has no statuses, and folding them into Design would
        // invent a pipeline stage they were never in.
        var (vm, _, _, _, _, _) = Open();

        Assert.Equal(AssetStatuses.InOrder.Count + 1, vm.Columns.Count);
        Assert.Null(vm.Columns[^1].Status);
        Assert.Equal(3, vm.Columns[^1].Count);
    }

    [Fact]
    public void DraggingBetweenColumnsMovesOneDocument()
    {
        var (vm, _, _, walk, idle, _) = Open();
        var row = vm.Rows.First(r => r.Document?.Id == walk.Id);

        vm.MoveToStatus((row, AssetStatus.Review));

        Assert.Equal(AssetStatus.Review, walk.Status);
        Assert.Null(idle.Status);
        Assert.Contains("Review", vm.Status);
    }

    // ---- people (Q43's registry, Q45's boundary) --------------------------------------------

    [Fact]
    public void RenamingSomebodyFixesEveryRowAtOnce()
    {
        // The whole reason a registry won over a typed name.
        var (vm, _, _, _, _, _) = Open();
        vm.NewPersonName = "Ana";
        vm.AddPersonCommand.Execute(null);
        vm.SetSelection(vm.Rows.Where(r => r.Document is not null));
        vm.AssignSelection(vm.People[0]);

        vm.People[0].Name = "Ana Ruiz";
        vm.Rebuild();

        Assert.All(
            vm.Rows.Where(r => r.Document is not null),
            r => Assert.Equal("Ana Ruiz", r.AssigneeName));
    }

    [Fact]
    public void RemovingSomebodySaysWhatItCostsBeforeItHappens()
    {
        // Q35's pattern: the specific list, never a bare "are you sure".
        var (vm, _, _, _, _, _) = Open();
        vm.NewPersonName = "Ana";
        vm.AddPersonCommand.Execute(null);
        vm.SetSelection(vm.Rows.Where(r => r.Document is not null));
        vm.AssignSelection(vm.People[0]);

        var cost = vm.WhatRemovingCosts(vm.People[0].Person);
        output.WriteLine(cost);

        Assert.Contains("3 documents", cost);
        Assert.Contains("unassigned", cost);
    }

    [Fact]
    public void UnassigningIsInTheSameListAsAssigning()
    {
        // Taking somebody off nine rows must not be nine right-clicks, and a
        // ComboBox cannot offer a null item — hence the sentinel.
        var (vm, _, _, walk, _, _) = Open();
        vm.NewPersonName = "Ana";
        vm.AddPersonCommand.Execute(null);
        vm.SetSelection(vm.Rows.Where(r => r.Document is not null));
        vm.AssignSelection(vm.People[0]);
        Assert.NotNull(walk.AssigneeId);

        vm.AssignSelection(vm.AssignChoices[0]);   // "— nobody —"

        Assert.Null(walk.AssigneeId);
        Assert.Contains("unassigned", vm.Status);
    }

    [Fact]
    public void RemovingTheFilteredPersonClearsTheFilter()
    {
        // Otherwise the window shows an empty tree and nothing says why.
        var (vm, _, _, _, _, _) = Open();
        vm.NewPersonName = "Ana";
        vm.AddPersonCommand.Execute(null);
        var ana = vm.People[0];
        vm.AssigneeFilter = ana;

        vm.RemovePersonCommand.Execute(ana);

        Assert.Null(vm.AssigneeFilter);
        Assert.NotEmpty(vm.Rows);
    }

    // ---- the assets tab -----------------------------------------------------------------

    [Fact]
    public void TheAssetsTabShowsAllThreeLevelsAtOnce()
    {
        // The tab a context menu cannot be: a menu declares on one scope and
        // shows nothing about the others.
        var (vm, project, knight, walk, _, _) = Open();
        ResourceScopes.Declare(project.Manifest, null, PaletteScopes.Kind, "studio");
        ResourceScopes.Declare(project.Manifest, knight, PaletteScopes.Kind, "knight-red");
        ResourceScopes.DeclareOn(walk, PaletteScopes.Kind, "just-this-one");
        vm.Rebuild();

        var scopes = vm.Assets;

        Assert.Equal("Production", scopes[0].Name);
        Assert.Contains("studio", Palette(scopes[0]));
        Assert.Contains("knight-red", Palette(scopes.Single(s => s.Name == "Knight")));
        Assert.Contains("just-this-one", Palette(scopes.Single(s => s.Name == "walk")));

        static string Palette(AssetScope scope) =>
            scope.Cells.Single(c => c.Kind == PaletteScopes.Kind).Text;
    }

    [Fact]
    public void AScopeThatDeclaresNothingSaysSo()
    {
        var (vm, _, _, _, _, _) = Open();

        Assert.All(vm.Assets, s => Assert.True(s.DeclaresNothing));
    }

    // ---- the Assets tab writes (gap 1) ------------------------------------------------------

    [Fact]
    public void SharingSomethingWithAScopeDeclaresItThere()
    {
        var (vm, project, knight, _, _, _) = Open();
        project.Palettes.Add(new Palette { Name = "Studio warms" });
        vm.Rebuild();
        vm.SelectedScope = vm.Assets.Single(s => s.Name == "Knight");

        var offer = vm.OfferChoices.Single(o => o.Label.Contains("Studio warms"));
        vm.DeclareOnScope(offer);

        var declared = Assert.Single(knight.Resources!);
        Assert.Equal(PaletteScopes.Kind, declared.Kind);
        Assert.Equal(project.Palettes[0].Id, declared.Id);
    }

    [Fact]
    public void TheFirstDeclarationOfAKindSaysThatScopingIsNowOn()
    {
        // A picker that quietly shrinks is a bad way to learn that everything
        // stopped applying everywhere.
        var (vm, project, knight, _, _, _) = Open();
        project.Palettes.Add(new Palette { Name = "Studio warms" });
        vm.Rebuild();
        vm.SelectedScope = vm.Assets.Single(s => s.Name == "Knight");

        vm.DeclareOnScope(vm.OfferChoices.First());
        output.WriteLine(vm.Status);

        Assert.Contains("now scoped", vm.Status);
    }

    [Fact]
    public void ADocumentCanDeclareSomethingOfItsOwn()
    {
        // The narrowest tier, which had no target at all before this branch.
        var (vm, project, _, walk, _, _) = Open();
        project.Palettes.Add(new Palette { Name = "Just this one" });
        vm.Rebuild();
        vm.SelectedScope = vm.Assets.Single(s => s.Name == "walk");

        vm.DeclareOnScope(vm.OfferChoices.First());

        Assert.Single(walk.Resources!);
        Assert.Equal(project.Palettes[0].Id, ResourceScopes.Nearest(
            project.Manifest, walk, PaletteScopes.Kind)!.Id);
    }

    [Fact]
    public void TakingBackTheLastDeclarationSaysEverythingAppliesAgain()
    {
        // The other half of the sentence: `AnyDeclared` is the switch, so
        // undeclaring the last one is also a change of behaviour from one click.
        var (vm, project, _, _, _, _) = Open();
        project.Palettes.Add(new Palette { Name = "Studio warms" });
        vm.Rebuild();
        vm.SelectedScope = vm.Assets.Single(s => s.Name == "Knight");
        vm.DeclareOnScope(vm.OfferChoices.First());

        var declaration = vm.Assets.Single(s => s.Name == "Knight").All[0];
        vm.UndeclareOnScope(declaration);
        output.WriteLine(vm.Status);

        Assert.Contains("everything applies again", vm.Status);
        Assert.Empty(vm.Assets.Single(s => s.Name == "Knight").All);
    }

    [Fact]
    public void UndeclaringEmptiesBackToNothing()
    {
        // Absent unless used, in both directions.
        var (vm, project, knight, _, _, _) = Open();
        project.Palettes.Add(new Palette { Name = "Studio warms" });
        vm.Rebuild();
        vm.SelectedScope = vm.Assets.Single(s => s.Name == "Knight");
        vm.DeclareOnScope(vm.OfferChoices.First());

        vm.UndeclareOnScope(vm.Assets.Single(s => s.Name == "Knight").All[0]);

        Assert.Null(knight.Resources);
    }

    [Fact]
    public void SomethingAlreadySharedHereIsNotOfferedTwice()
    {
        var (vm, project, _, _, _, _) = Open();
        project.Palettes.Add(new Palette { Name = "Studio warms" });
        vm.Rebuild();
        vm.SelectedScope = vm.Assets.Single(s => s.Name == "Knight");
        var before = vm.OfferChoices.Count;

        vm.DeclareOnScope(vm.OfferChoices.First());

        Assert.Equal(before - 1, vm.OfferChoices.Count);
    }

    [Fact]
    public void AChipReadsAsANameRatherThanAnId()
    {
        var (vm, project, _, _, _, _) = Open();
        project.Palettes.Add(new Palette { Name = "Studio warms" });
        vm.Rebuild();
        vm.SelectedScope = vm.Assets.Single(s => s.Name == "Knight");
        vm.DeclareOnScope(vm.OfferChoices.First());

        Assert.Equal("Studio warms", vm.Assets.Single(s => s.Name == "Knight").All[0].Name);
    }

    // ---- the facet editor (gap 2, and Q39's cost) --------------------------------------------

    [Fact]
    public void TheFacetEditorAppearsForExactlyOneFolder()
    {
        // Notes, a pivot and a reading are per-folder values, and applying one
        // across nine folders would mean deciding what "the notes" of nine are.
        var (vm, _, knight, _, _, _) = Open();

        vm.SetSelection(vm.Rows.Where(r => r.IsFolder));
        Assert.True(vm.IsEditingFolder);
        Assert.Same(knight, vm.EditingFolder);

        vm.SetSelection(vm.Rows);
        Assert.False(vm.IsEditingFolder);

        vm.SetSelection(vm.Rows.Where(r => r.Document is not null).Take(1));
        Assert.False(vm.IsEditingFolder);
    }

    [Fact]
    public void NotesAreWrittenThroughAndEmptyBackToNothing()
    {
        var (vm, _, knight, _, _, _) = Open();
        vm.SetSelection(vm.Rows.Where(r => r.IsFolder));

        vm.FolderNotes = "Rain on the window.";
        Assert.Equal("Rain on the window.", knight.Notes);

        vm.FolderNotes = "   ";
        Assert.Null(knight.Notes);
    }

    [Fact]
    public void APivotIsGivenAndTakenAway()
    {
        var (vm, _, knight, _, _, _) = Open();
        vm.SetSelection(vm.Rows.Where(r => r.IsFolder));

        vm.TogglePivotCommand.Execute(null);
        Assert.NotNull(knight.Pivot);
        Assert.Contains("registers its frames on it", vm.Status);

        vm.TogglePivotCommand.Execute(null);
        Assert.Null(knight.Pivot);
    }

    [Fact]
    public void ClearingAReadingNamesWhatItCostsFirst()
    {
        // Q35's condition, and with Q39 keeping the facets behind a click this
        // sentence is the only place an artist is told.
        var (vm, _, knight, _, _, _) = Open();
        knight.Taxonomy = new SubjectTaxonomy
        {
            Kind = "biped",
            Parts = [new SubjectPart { Name = "torso" }],
            Reviewed = true,
        };
        knight.Pivot = new Pivot();
        vm.Rebuild();
        vm.SetSelection(vm.Rows.Where(r => r.IsFolder));

        output.WriteLine(vm.WhatClearingCosts);
        Assert.Contains("corrected by hand", vm.WhatClearingCosts);
        Assert.Contains("pivot", vm.WhatClearingCosts);

        vm.ClearReadingCommand.Execute(null);

        Assert.Null(knight.Taxonomy);
        // Only the reading. A pivot on a folder nothing has read is still a
        // pivot — the warning says what stops meaning anything, not what is
        // deleted.
        Assert.NotNull(knight.Pivot);
    }

    [Fact]
    public void TheReviewedFlagCanFinallyBeSet()
    {
        // It shipped in PR #48 with nothing that could set it, and the refusal
        // message said "clear it first" about a control that did not exist.
        var (vm, _, knight, _, _, _) = Open();
        knight.Taxonomy = new SubjectTaxonomy { Kind = "biped" };
        vm.Rebuild();
        vm.SetSelection(vm.Rows.Where(r => r.IsFolder));

        vm.MarkReadingReviewedCommand.Execute(null);

        Assert.True(knight.Taxonomy!.Reviewed);
        Assert.Contains("A re-read will refuse", vm.Status);
    }

    [Fact]
    public void RemovingAVariantKeepsTheArtItReplaced()
    {
        // Removing a variant must not be the fastest way to delete the drawings
        // made for it.
        var (vm, project, knight, walk, _, _) = Open();
        var variant = ProjectIo.AddVariant(project, knight, "Winter");
        var over = ProjectIo.OverrideDocument(
            project, knight, variant, walk, DocumentFactory.CreateDoc(64, 64, 12));
        vm.Rebuild();
        vm.SetSelection(vm.Rows.Where(r => r.IsFolder));

        vm.RemoveVariantCommand.Execute(variant);

        Assert.Null(knight.Variants);
        Assert.Contains(over, project.Manifest.Documents);
        Assert.Contains("stay in the folder", vm.Status);
    }

    // ---- the Export tab (gap 4) -------------------------------------------------------------

    [Fact]
    public void TheExportTabShowsWhatWouldBeWritten()
    {
        // ExportPlan produced this already and only a confirmation dialog read
        // it — a plan visible for half a second is a plan nobody checks.
        var (vm, project, knight, _, _, _) = Open();
        ExportScopes.SetPreset(
            project.Manifest, knight,
            (project.Manifest.ExportPresets ??= [new ExportPreset
            {
                Name = "Sheet", Grouping = ExportGrouping.OneArtifact,
            }])[0].Id);
        vm.Rebuild();

        var sheet = Assert.Single(vm.ExportRows, r => r.Scope == "Knight");
        Assert.Equal("Sheet", sheet.Preset);
        Assert.Equal(2, sheet.Count);
        output.WriteLine(vm.ExportSummary);
        Assert.Contains("document", vm.ExportSummary);
    }

    [Fact]
    public void TheExportTabSaysWhatIsHeldBackByStatus()
    {
        // The number worth checking: it is how you learn most of a scope is
        // excluded before wondering why the sheet came out half empty.
        var (vm, project, knight, walk, _, _) = Open();
        var preset = new ExportPreset
        {
            Name = "Ready only",
            Grouping = ExportGrouping.OneArtifact,
            IncludeStatuses = [AssetStatus.Ready],
        };
        project.Manifest.ExportPresets = [preset];
        ExportScopes.SetPreset(project.Manifest, knight, preset.Id);
        walk.Status = AssetStatus.Ready;
        vm.Rebuild();

        var sheet = Assert.Single(vm.ExportRows, r => r.Scope == "Knight");
        Assert.True(sheet.HasExcluded);
        Assert.Equal(1, sheet.Count);
        Assert.Contains("held back by status", vm.ExportSummary);
    }

    // ---- the footer ------------------------------------------------------------------------

    [Fact]
    public void TheFooterCountsWhatIsTrue()
    {
        var (vm, _, _, walk, _, _) = Open();
        vm.SetSelection([vm.Rows.First(r => r.Document?.Id == walk.Id)]);
        vm.SetStatus(AssetStatus.Ready);

        output.WriteLine(vm.Summary);

        Assert.Contains("3 documents", vm.Summary);
        Assert.Contains("1 Ready", vm.Summary);
        Assert.Contains("2 with no status", vm.Summary);
        Assert.Contains("3 unassigned", vm.Summary);
        // Absent rather than zero, so the footer reads as facts.
        Assert.DoesNotContain("Draft", vm.Summary);
    }

    // ---- character sheets (Q25 re-answered) --------------------------------------------------

    [Fact]
    public void ASheetIsARowUnderItsFolder()
    {
        var (vm, project, knight, _, _, _) = Open();
        var sheet = ProjectSheets.Add(project, "Knight", knight);
        vm.Rebuild();

        var row = vm.Rows.Single(r => r.Sheet?.Id == sheet.Id);
        Assert.Equal(knight.Id, row.Folder!.Id);
        Assert.True(row.IsSheet);
        Assert.False(row.IsFolder);
        // Reference art carries no production facets.
        Assert.False(row.HasStatus);
        Assert.Empty(row.OwnTags);
    }

    /// <summary>The owner's sentence: "through the project manager we can re-assign".</summary>
    [Fact]
    public void FilingASelectedSheetSomewhereElseMovesItsVisibility()
    {
        var (vm, project, knight, _, _, _) = Open();
        var goblin = ProjectFolders.Add(project.Manifest, "Goblin");
        var sheet = ProjectSheets.Add(project, "Knight", knight);
        vm.Rebuild();

        vm.SetSelection(vm.Rows.Where(r => r.Sheet is not null));
        Assert.True(vm.HasSheetSelection);
        var target = vm.SheetHomeChoices.Single(c => c.Folder?.Id == goblin.Id);
        vm.FileSelectedSheets(target);

        output.WriteLine(vm.Status);
        Assert.Equal(goblin.Id, ProjectSheets.FindRef(project.Manifest, sheet.Id)!.FolderId);
        Assert.Equal(goblin.Id, vm.Rows.Single(r => r.Sheet is not null).Folder!.Id);
    }

    /// <summary>A bulk tag over a mixed selection leaves the sheet's folder alone.</summary>
    /// <remarks>
    /// The trap is the fallback: a sheet row carries its folder so the window can
    /// re-assign it, and the tag command's "not a document, so tag the folder"
    /// branch would have tagged that folder for a row that only *lives* there.
    /// </remarks>
    [Fact]
    public void TaggingASelectionWithASheetInItDoesNotTagTheSheetsFolder()
    {
        var (vm, project, knight, _, _, _) = Open();
        ProjectSheets.Add(project, "Knight", knight);
        vm.Rebuild();

        vm.SetSelection(vm.Rows.Where(r => r.Sheet is not null));
        vm.TagSelection("hero");

        Assert.Null(knight.Tags);
        Assert.Contains("Nothing changed", vm.Status);
    }

    // ---- the window itself, which is the half no view-model test reaches ---------------------

    /// <summary>
    /// B163: opening the project manager crashed, and every test above it passed.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The split that makes this file cheap — drive the view model, never make a
    /// window — left the window with no test at all, so a bad static field
    /// initialiser (<c>DataFormat.CreateStringApplicationFormat("lightbox/status-card")</c>,
    /// whose identifier Avalonia rejects) shipped as a <c>TypeInitializationException</c>
    /// on the first click of Project.
    /// </para>
    /// <para>
    /// A type initialiser throws <em>once</em> and is then cached, so this has to
    /// be the construction that happens first in the process — which it is, being
    /// the only test here that touches the type.
    /// </para>
    /// </remarks>
    [AvaloniaFact]
    public void TheWindowOpens()
    {
        var project = ProjectIo.Create("Production", "/nowhere.lbproj");
        Add(project, "walk", null);

        var window = new ProjectWindow(project);

        Assert.NotNull(window.DataContext);
    }

    // ---- creating structure from the window -------------------------------------
    //
    // The docker's rules, unchanged: it lands where the selection is (B85),
    // the name is asked first and cancelling creates nothing (B65). What the
    // window adds is the save — created here means on disk, so the docker and
    // a file manager both show it without a second gesture.

    /// <summary>A project on real disk, wired the way the main window wires it.</summary>
    private static (ProjectWindowViewModel Vm, Project P, ProjectFolder Knight, HashSet<string> Dirty)
        OpenOnDisk(string root)
    {
        var project = ProjectIo.Create("Production", root);
        var knight = ProjectFolders.Add(project.Manifest, "Knight");
        Add(project, "walk", knight);
        var dirty = new HashSet<string>();
        var vm = new ProjectWindowViewModel(project)
        {
            NewDocument = () => DocumentFactory.CreateDoc(32, 32, 12),
            DocumentCreated = r => dirty.Add(r.Id),
            RequestSave = () => ProjectIo.Save(project, dirty),
        };
        return (vm, project, knight, dirty);
    }

    private static string TempRoot() =>
        Path.Combine(Path.GetTempPath(), $"lightbox-projwin-{Guid.NewGuid():N}.lbproj");

    private static void Drop(string root)
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }

    [Fact]
    public void AFolderMadeHereLandsWhereTheSelectionIsAndOnDisk()
    {
        var root = TempRoot();
        try
        {
            var (vm, _, knight, _) = OpenOnDisk(root);
            vm.SetSelection(vm.Rows.Where(r => r.IsFolder && r.Folder!.Id == knight.Id));

            var made = vm.AddFolder("Poses");

            Assert.Equal(knight.Id, made.ParentId);
            Assert.Contains(vm.Rows, r => r.IsFolder && ReferenceEquals(r.Folder, made));
            // The save materialised it, so a file manager agrees with the tree.
            Assert.True(Directory.Exists(Path.Combine(root, "knight", "poses")));
            Assert.Contains("written to disk", vm.Status);
        }
        finally
        {
            Drop(root);
        }
    }

    [Fact]
    public void ADocumentMadeHereIsWrittenAndArrivesAsDraft()
    {
        var root = TempRoot();
        try
        {
            var (vm, project, knight, _) = OpenOnDisk(root);
            vm.SetSelection(vm.Rows.Where(r => r.IsFolder && r.Folder!.Id == knight.Id));

            var made = vm.AddDocument("Knight - run");

            Assert.Equal(knight.Id, made.FolderId);
            Assert.True(File.Exists(Path.Combine(root, "knight", "knight-run.lightbox.json")));
            // The save is what put it in the pipeline: first write means Draft.
            Assert.Equal(AssetStatus.Draft, made.Status);
            // And the docker, reading the same manifest, lists it.
            using var docker = new ProjectViewModel(
                () => DocumentFactory.CreateDoc(32, 32, 12), (_, _) => { }, () => { })
            {
                Project = project,
            };
            Assert.Contains(docker.Rows, r => r.Animation?.Id == made.Id);
        }
        finally
        {
            Drop(root);
        }
    }

    [Fact]
    public async Task CancellingTheNamePromptCreatesNothing()
    {
        var root = TempRoot();
        try
        {
            var (vm, project, knight, _) = OpenOnDisk(root);
            vm.SetSelection(vm.Rows.Where(r => r.IsFolder && r.Folder!.Id == knight.Id));
            var suggestions = new List<string>();
            vm.AskName = (_, suggested) =>
            {
                suggestions.Add(suggested);
                return Task.FromResult<string?>(null);   // the artist cancels
            };
            var folders = ProjectFolders.All(project.Manifest).Count;
            var documents = project.Manifest.Documents.Count;

            await vm.CreateFolderAsync();
            await vm.CreateDocumentAsync();

            Assert.Equal(folders, ProjectFolders.All(project.Manifest).Count);
            Assert.Equal(documents, project.Manifest.Documents.Count);
            // The document box offered the folder's stem (B107), so naming is
            // a continuation rather than a blank page.
            Assert.Equal($"Knight{ProjectViewModel.NameSeparator}", suggestions[1]);
        }
        finally
        {
            Drop(root);
        }
    }

    // ---- the asset library -------------------------------------------------------

    /// <summary>A project holding one asset of each library kind.</summary>
    private static (ProjectWindowViewModel Vm, Project P, ProjectFolder Knight, SheetRef Sheet)
        OpenWithAssets(string root)
    {
        var project = ProjectIo.Create("Production", root);
        var knight = ProjectFolders.Add(project.Manifest, "Knight");
        Add(project, "walk", knight);
        var colourKey = Add(project, "colour key", knight);
        Templates.SetTemplate(project.Loaded[colourKey.Id], true);
        project.Palettes.Add(new Palette { Name = "Knight warms" });
        var gradient = new Gradient { Name = "Dusk" };
        project.Gradients[gradient.Id] = gradient;
        var symbol = new Symbol { Name = "Shield" };
        project.Symbols[symbol.Id] = symbol;
        (project.Manifest.Tips ??= []).Add(new BrushTip { Name = "Dry rake" });
        ProjectSheets.Add(project, "Knight sheet", knight);
        ProjectIo.Save(project);   // sheets refile disk-first, so it has to exist
        var vm = new ProjectWindowViewModel(project);
        return (vm, project, knight, project.Manifest.Sheets!.Single());
    }

    [Fact]
    public void TheLibraryListsEveryAssetWearingItsKind()
    {
        var root = TempRoot();
        try
        {
            var (vm, _, _, _) = OpenWithAssets(root);

            var kinds = vm.Library.Select(a => a.Designation).ToList();
            output.WriteLine(string.Join(", ", vm.Library.Select(a => $"{a.Glyph} {a.Designation} {a.Name}")));
            Assert.Equal(["Reference", "Palette", "Gradient", "Brush tip", "Symbol", "Template"], kinds);
            // The designation and the glyph are both automatic and both
            // per-kind unique — recognisable before the name is read.
            Assert.Equal(vm.Library.Count, vm.Library.Select(a => a.Glyph).Distinct().Count());
        }
        finally
        {
            Drop(root);
        }
    }

    [Fact]
    public void DroppingAPaletteOnAFolderDeclaresItAndSaysWhatItFeeds()
    {
        var root = TempRoot();
        try
        {
            var (vm, project, knight, _) = OpenWithAssets(root);
            var palette = vm.Library.Single(a => a.Designation == "Palette");
            var scope = vm.Assets.Single(s => s.Folder?.Id == knight.Id);

            vm.DropOnScope(palette, scope);

            Assert.Contains(knight.Resources ?? [],
                r => r.Kind == PaletteScopes.Kind && r.Id == palette.Id);
            output.WriteLine(vm.Status);
            // The point of the gesture is the inheritance, and it is invisible
            // from the row — so the window says it.
            Assert.Contains("feeds every document under “Knight”", vm.Status);
            _ = project;
        }
        finally
        {
            Drop(root);
        }
    }

    [Fact]
    public void DroppingASheetOnAFolderRefilesItRatherThanDeclaring()
    {
        var root = TempRoot();
        try
        {
            var (vm, project, knight, sheet) = OpenWithAssets(root);
            var goblin = ProjectFolders.Add(project.Manifest, "Goblin");
            ProjectIo.Save(project);
            vm.Rebuild();
            var entry = vm.Library.Single(a => a.Designation == "Reference");
            var scope = vm.Assets.Single(s => s.Folder?.Id == goblin.Id);

            vm.DropOnScope(entry, scope);

            // Filed, because filing is what feeds a folder's documents
            // (ProjectSheets.VisibleTo). A declaration here would be an entry
            // nothing reads — B133's shape exactly.
            Assert.Equal(goblin.Id, sheet.FolderId);
            Assert.DoesNotContain(goblin.Resources ?? [], r => r.Kind == ReferenceScopes.Kind);
            Assert.Contains("feeds every document under it", vm.Status);
        }
        finally
        {
            Drop(root);
        }
    }

    [Fact]
    public void ToggleReachPublishesAndTakesBack()
    {
        var root = TempRoot();
        try
        {
            var (vm, _, knight, _) = OpenWithAssets(root);
            var palette = vm.Library.Single(a => a.Designation == "Palette");
            vm.DropOnScope(palette, vm.Assets.Single(s => s.Folder?.Id == knight.Id));
            // The knight's row also wears its sheet's pill now; the palette
            // declaration is the one with verbs.
            var declared = vm.Assets.Single(s => s.Folder?.Id == knight.Id)
                .All.Single(d => d.Sheet is null);
            Assert.True(declared.CanReach);
            Assert.False(declared.IsPublished);

            vm.ToggleReach(declared);
            Assert.Equal(ResourceReach.Project, declared.Resource.ReachOrDefault);

            vm.ToggleReach(declared);
            Assert.Equal(ResourceReach.Subtree, declared.Resource.ReachOrDefault);
        }
        finally
        {
            Drop(root);
        }
    }

    [Fact]
    public void DroppingATemplateSetsTheScopesOneDefault()
    {
        // A template drags like any other asset and lands differently: a scope
        // starts new documents from one template, so a drop replaces rather
        // than accumulates — SetDefault's rule, now reachable by gesture.
        var root = TempRoot();
        try
        {
            var (vm, project, knight, _) = OpenWithAssets(root);
            var second = Add(project, "model sheet base", knight);
            Templates.SetTemplate(project.Loaded[second.Id], true);
            ProjectIo.Save(project);
            vm.Rebuild();
            var templates = vm.Library.Where(a => a.Designation == "Template").ToList();
            Assert.Equal(2, templates.Count);
            var scope = vm.Assets.Single(s => s.Folder?.Id == knight.Id);

            vm.DropOnScope(templates[0], scope);
            vm.DropOnScope(templates[1], vm.Assets.Single(s => s.Folder?.Id == knight.Id));

            // One default, the second — and the replacement was said out loud.
            var declared = Assert.Single(
                knight.Resources ?? [], r => r.Kind == TemplateScopes.Kind);
            Assert.Equal(templates[1].Id, declared.Id);
            output.WriteLine(vm.Status);
            Assert.Contains("start from", vm.Status);
            Assert.Contains("replaces", vm.Status);
            Assert.Equal(templates[1].Id, TemplateScopes.DefaultFor(
                project.Manifest, knight));
        }
        finally
        {
            Drop(root);
        }
    }

    [Fact]
    public void ATemplateDroppedOnADocumentIsRefusedWithAReason()
    {
        var root = TempRoot();
        try
        {
            var (vm, project, _, _) = OpenWithAssets(root);
            var template = vm.Library.First(a => a.Designation == "Template");
            var walk = project.Manifest.Documents.Single(d => d.Name == "walk");
            var scope = vm.Assets.Single(s => s.Document?.Id == walk.Id);

            vm.DropOnScope(template, scope);

            Assert.Null(walk.Resources);
            Assert.Contains("folder or on the project", vm.Status);
            // And the share picker never offers it there either — an entry
            // TemplateScopes cannot resolve would be a dead declaration.
            vm.SelectedScope = scope;
            Assert.DoesNotContain(vm.OfferChoices, o => o.Kind == TemplateScopes.Kind);
        }
        finally
        {
            Drop(root);
        }
    }

    [Fact]
    public void ATemplateRowWearsItsDesignation()
    {
        var root = TempRoot();
        try
        {
            var (vm, project, _, _) = OpenWithAssets(root);
            var reference = project.Manifest.Documents.Single(d => d.IsTemplate == true);

            var row = vm.Rows.Single(r => r.Document?.Id == reference.Id);
            Assert.Equal("Template", row.Designation);
            Assert.Equal(AssetKinds.GlyphOf(TemplateScopes.Kind), row.Glyph);
            // An ordinary drawing still wears nothing.
            var walk = vm.Rows.Single(r => r.Document?.Name == "walk");
            Assert.False(walk.HasDesignation);
            Assert.Equal("▣", walk.Glyph);
        }
        finally
        {
            Drop(root);
        }
    }

    // ---- rearranging the hierarchy by drag -----------------------------------------

    [Fact]
    public void DraggingAFolderToTheProjectRootReparentsIt()
    {
        var root = TempRoot();
        try
        {
            var (vm, project, knight, _) = OpenOnDisk(root);
            var poses = ProjectFolders.Add(project.Manifest, "Poses", knight);
            vm.Rebuild();
            var row = vm.Rows.Single(r => r.IsFolder && ReferenceEquals(r.Folder, poses));

            Assert.True(vm.MoveTo(row, destination: null));

            Assert.Null(poses.ParentId);
            Assert.Contains("to the project", vm.Status);
        }
        finally
        {
            Drop(root);
        }
    }

    [Fact]
    public void DroppingOnTheLinePlacesItBeforeTheTarget()
    {
        var root = TempRoot();
        try
        {
            var (vm, project, knight, _) = OpenWithAssets(root);
            // Alphabetical until arranged: colour key, then walk.
            Assert.Equal(
                ["colour key", "walk"],
                ProjectFolders.InOrder(project.Manifest, knight).Select(d => d.Name));
            var walk = vm.Rows.Single(r => r.Document?.Name == "walk");
            var colourKey = vm.Rows.Single(r => r.Document?.Name == "colour key");

            Assert.True(vm.MoveBefore(walk, colourKey));

            // The drop materialised the order the line promised.
            Assert.Equal(
                ["walk", "colour key"],
                ProjectFolders.InOrder(project.Manifest, knight).Select(d => d.Name));
        }
        finally
        {
            Drop(root);
        }
    }

    [Fact]
    public void MovingADocumentBetweenFoldersMovesItsFileToo()
    {
        var root = TempRoot();
        try
        {
            var (vm, project, _, _) = OpenWithAssets(root);
            var goblin = ProjectFolders.Add(project.Manifest, "Goblin");
            ProjectIo.Save(project);
            vm.Rebuild();
            var walk = vm.Rows.Single(r => r.Document?.Name == "walk");

            Assert.True(vm.MoveTo(walk, goblin));

            Assert.Equal(goblin.Id, walk.Document!.FolderId);
            Assert.False(File.Exists(Path.Combine(root, "knight", "walk.lightbox.json")));
            Assert.True(File.Exists(Path.Combine(root, "goblin", "walk.lightbox.json")));
        }
        finally
        {
            Drop(root);
        }
    }

    [Fact]
    public void TheAssetsTabMovesTheSameHierarchy()
    {
        var root = TempRoot();
        try
        {
            var (vm, project, knight, _) = OpenWithAssets(root);
            var poses = ProjectFolders.Add(project.Manifest, "Poses", knight);
            vm.Rebuild();
            var scope = vm.Assets.Single(s => s.Folder?.Id == poses.Id);

            // Onto the project row: out of every folder.
            Assert.True(vm.MoveTo(scope, destination: null));

            Assert.Null(poses.ParentId);
        }
        finally
        {
            Drop(root);
        }
    }

    // ---- renaming in place ---------------------------------------------------------

    [Fact]
    public void RenamingARowRenamesTheFileToo()
    {
        var root = TempRoot();
        try
        {
            var (vm, project, _, _) = OpenWithAssets(root);
            var walk = vm.Rows.Single(r => r.Document?.Name == "walk");

            Assert.True(vm.Rename(walk, "stride"));

            Assert.Contains(project.Manifest.Documents, d => d.Name == "stride");
            Assert.False(File.Exists(Path.Combine(root, "knight", "walk.lightbox.json")));
            Assert.True(File.Exists(Path.Combine(root, "knight", "stride.lightbox.json")));
        }
        finally
        {
            Drop(root);
        }
    }

    [Fact]
    public void AnEmptyOrUnchangedRenameChangesNothing()
    {
        var root = TempRoot();
        try
        {
            var (vm, project, _, _) = OpenWithAssets(root);
            var walk = vm.Rows.Single(r => r.Document?.Name == "walk");
            walk.IsRenaming = true;

            Assert.False(vm.Rename(walk, "   "));
            Assert.Contains(project.Manifest.Documents, d => d.Name == "walk");

            var again = vm.Rows.Single(r => r.Document?.Name == "walk");
            Assert.True(vm.Rename(again, "walk"));   // not a change, not a failure
            Assert.False(again.IsRenaming);
        }
        finally
        {
            Drop(root);
        }
    }

    // ---- removing and deleting -----------------------------------------------------

    [Fact]
    public void RemovingARowLeavesTheDiskAlone()
    {
        var root = TempRoot();
        try
        {
            var (vm, project, _, _) = OpenWithAssets(root);
            var walk = vm.Rows.Single(r => r.Document?.Name == "walk");

            Assert.True(vm.RemoveFromProject(walk));

            Assert.DoesNotContain(project.Manifest.Documents, d => d.Name == "walk");
            Assert.True(File.Exists(Path.Combine(root, "knight", "walk.lightbox.json")));
            Assert.Contains("still on disk", vm.Status);
        }
        finally
        {
            Drop(root);
        }
    }

    [Fact]
    public void RemovingAFolderReturnsItsDocumentsToTheRoot()
    {
        var root = TempRoot();
        try
        {
            var (vm, project, knight, _) = OpenWithAssets(root);
            var row = vm.Rows.Single(r => ReferenceEquals(r.Folder, knight) && r.IsFolder);

            Assert.True(vm.RemoveFromProject(row));

            Assert.Empty(project.Manifest.Folders ?? []);
            Assert.All(project.Manifest.Documents, d => Assert.Null(d.FolderId));
            Assert.True(Directory.Exists(Path.Combine(root, "knight")));
        }
        finally
        {
            Drop(root);
        }
    }

    [Fact]
    public void DeletingARowDeletesTheFileToo()
    {
        var root = TempRoot();
        try
        {
            var (vm, project, _, _) = OpenWithAssets(root);
            var walk = vm.Rows.Single(r => r.Document?.Name == "walk");
            Assert.False(vm.DeleteNeedsConfirmation(walk));   // one file, one undoable mistake

            Assert.True(vm.DeleteFromDisk(walk));

            Assert.DoesNotContain(project.Manifest.Documents, d => d.Name == "walk");
            Assert.False(File.Exists(Path.Combine(root, "knight", "walk.lightbox.json")));
        }
        finally
        {
            Drop(root);
        }
    }

    [Fact]
    public void DeletingAFolderAsksFirstAndTakesEverythingBelow()
    {
        var root = TempRoot();
        try
        {
            var (vm, project, knight, _) = OpenWithAssets(root);
            var row = vm.Rows.Single(r => ReferenceEquals(r.Folder, knight) && r.IsFolder);

            Assert.True(vm.DeleteNeedsConfirmation(row));
            output.WriteLine(vm.DeleteWarning(row));
            Assert.Contains("inside it", vm.DeleteWarning(row));

            Assert.True(vm.DeleteFromDisk(row));

            Assert.Empty(project.Manifest.Folders ?? []);
            Assert.DoesNotContain(project.Manifest.Documents, d => d.Name == "walk");
            Assert.False(Directory.Exists(Path.Combine(root, "knight")));
        }
        finally
        {
            Drop(root);
        }
    }

    [Fact]
    public void DeletingAnAssetRetractsItsDeclarationsEverywhere()
    {
        var root = TempRoot();
        try
        {
            var (vm, project, knight, _) = OpenWithAssets(root);
            var palette = vm.Library.Single(a => a.Designation == "Palette");
            vm.DropOnScope(palette, vm.Assets.Single(s => s.Folder?.Id == knight.Id));
            Assert.Contains(knight.Resources!, r => r.Kind == PaletteScopes.Kind);

            Assert.True(vm.DeleteAsset(palette));

            Assert.Empty(project.Palettes);
            // The scope no longer offers a thing the project does not have.
            Assert.Null(knight.Resources);
        }
        finally
        {
            Drop(root);
        }
    }

    [Fact]
    public void ASymbolIsRefusedWithThePointerToItsOwnPanel()
    {
        var root = TempRoot();
        try
        {
            var (vm, project, _, _) = OpenWithAssets(root);
            var symbol = vm.Library.Single(a => a.Designation == "Symbol");

            Assert.False(vm.DeleteAsset(symbol));

            Assert.Single(project.Symbols);
            Assert.Contains("Symbols panel", vm.Status);
        }
        finally
        {
            Drop(root);
        }
    }

    [Fact]
    public async Task RenamingTheProjectRenamesTheFolderOnDisk()
    {
        var root = TempRoot();
        try
        {
            var (vm, project, _, _) = OpenOnDisk(root);
            ProjectIo.Save(project);   // the folder exists, so the rename moves it
            var name = $"Sequel-{Guid.NewGuid():N}";
            vm.AskName = (_, _) => Task.FromResult<string?>(name);

            await vm.RenameProjectAsync();
            output.WriteLine(vm.Status);

            Assert.Equal(name, project.Name);
            Assert.Contains(name, vm.Title);
            Assert.True(Directory.Exists(project.Root));
            // The folder keeps the suffix it had — .lbproj belongs to it.
            Assert.EndsWith($"{name}.lbproj", project.Root);
            Assert.False(Directory.Exists(root));
        }
        finally
        {
            Drop(root);
            foreach (var renamed in Directory.GetDirectories(Path.GetTempPath(), "Sequel-*.lbproj"))
            {
                Directory.Delete(renamed, recursive: true);
            }
        }
    }

    // ---- every kind wears its pill (owner's report: they were inconsistent) --------

    [Fact]
    public void ASheetFiledOnAFolderWearsAPillOnItsScopeRow()
    {
        var root = TempRoot();
        try
        {
            var (vm, _, knight, sheet) = OpenWithAssets(root);
            var scope = vm.Assets.Single(s => s.Folder?.Id == knight.Id);

            var pill = scope.All.Single(d => d.Sheet?.Id == sheet.Id);
            Assert.Equal("Reference", pill.Designation);
            // Filing is not a declaration: no ✕ (un-sharing would actually
            // mean re-filing project-wide) and no reach switch.
            Assert.False(pill.CanRemove);
            Assert.False(pill.CanReach);
        }
        finally
        {
            Drop(root);
        }
    }

    [Fact]
    public void ATemplateDefaultWearsAPillOnItsScopeRow()
    {
        // Pinned because the report said templates did not pill — they do,
        // through the ordinary declaration path, and this keeps it so.
        var root = TempRoot();
        try
        {
            var (vm, _, knight, _) = OpenWithAssets(root);
            var template = vm.Library.First(a => a.Designation == "Template");
            vm.DropOnScope(template, vm.Assets.Single(s => s.Folder?.Id == knight.Id));

            var scope = vm.Assets.Single(s => s.Folder?.Id == knight.Id);
            var pill = scope.All.Single(d => d.Designation == "Template");
            Assert.Equal(template.Name, pill.Name);
            Assert.True(pill.CanRemove);   // a default can be taken back
        }
        finally
        {
            Drop(root);
        }
    }

    // ---- running the export plan from the Export tab -------------------------------

    [Fact]
    public async Task TheExportTabRunsThePlanThroughTheOneRunner()
    {
        var root = TempRoot();
        try
        {
            var (vm, project, knight, _) = OpenWithAssets(root);
            var outDir = Path.Combine(root, "out");
            Directory.CreateDirectory(outDir);
            var recorded = new List<string?>();
            // The docker's resolution, stubbed to the same shape it returns:
            // one grouped artifact holding both of the knight's documents.
            vm.ResolveExport = (folder, _) =>
            {
                var docs = project.Manifest.Documents
                    .Select(r => ProjectIo.LoadDocument(project, r)!)
                    .ToList();
                var names = project.Manifest.Documents.Select(d => d.Name).ToList();
                var preset = ExportPreset.BuiltIns.First();
                var artifact = ExportPlan
                    .For(project.Manifest, selection: null, _ => preset)
                    .First(a => !a.IsEmpty);
                return
                [
                    new ProjectViewModel.PlannedArtifact(
                        artifact, preset, docs, names, "knight",
                        Path.Combine(folder, "knight.png")),
                ];
            };
            vm.RecordExport = (_, path) => recorded.Add(path);

            var written = await vm.RunExportToAsync(outDir);

            Assert.Equal(1, written);
            Assert.True(File.Exists(Path.Combine(outDir, "knight.png")));
            // Both documents in one sheet, a clip apiece — the grouped plan
            // made runnable, which is what the tab's ▶ is for.
            var meta = System.Text.Json.JsonDocument
                .Parse(File.ReadAllText(Path.Combine(outDir, "knight.json"))).RootElement;
            Assert.Equal(
                2, meta.GetProperty("meta").GetProperty("frameTags").GetArrayLength());
            Assert.Single(recorded);
            output.WriteLine(vm.Status);
            Assert.Contains("Exported 1", vm.Status);
            _ = knight;
        }
        finally
        {
            Drop(root);
        }
    }

    // ---- creating assets from the Assets tab ---------------------------------------

    [Fact]
    public async Task TheAssetsTabCreatesAssetsWhereTheSelectionIs()
    {
        var root = TempRoot();
        try
        {
            var (vm, project, knight, _) = OpenOnDisk(root);
            vm.AskName = (kind, suggested) => Task.FromResult<string?>($"Made {kind}");
            vm.SelectedScope = vm.Assets.Single(s => s.Folder?.Id == knight.Id);

            await vm.CreateSheetAsync();
            var sheet = Assert.Single(project.Manifest.Sheets!);
            Assert.Equal(knight.Id, sheet.FolderId);
            Assert.Equal("Made reference sheet", sheet.Name);

            vm.SelectedScope = vm.Assets.Single(s => s.Folder?.Id == knight.Id);
            await vm.CreatePaletteAsync();
            var palette = Assert.Single(project.Palettes);
            // Made on a folder row, so it is shared there at once — that is
            // what making it *there* means — and the window says what it feeds.
            Assert.Contains(knight.Resources!, r => r.Kind == PaletteScopes.Kind && r.Id == palette.Id);
            output.WriteLine(vm.Status);
            Assert.Contains("feeds every document under it", vm.Status);

            vm.SelectedScope = vm.Assets.Single(s => s.Folder?.Id == knight.Id);
            await vm.CreateGradientAsync();
            Assert.Single(project.Gradients);

            vm.SelectedScope = vm.Assets.Single(s => s.Folder?.Id == knight.Id);
            await vm.CreateTemplateAsync();
            var template = project.Manifest.Documents.Single(d => d.Name == "Made template");
            Assert.True(template.IsTemplate);
            Assert.Equal(knight.Id, template.FolderId);
            // A template is machinery, not a deliverable: the first-save Draft
            // rule skips it, the way sheets never take a status at all.
            Assert.Null(template.Status);
            Assert.True(File.Exists(Path.Combine(root, "knight", "made-template.lightbox.json")));
        }
        finally
        {
            Drop(root);
        }
    }

    /// <summary>
    /// A template made on a folder row is a document filed in that folder, so
    /// it is offered the folder's stem the way New ▸ Document is (B107).
    /// </summary>
    [Fact]
    public async Task ATemplateMadeOnAFolderIsOfferedTheFoldersStem()
    {
        var root = TempRoot();
        try
        {
            var (vm, _, knight, _) = OpenOnDisk(root);
            var offered = new List<string>();
            vm.AskName = (_, suggested) =>
            {
                offered.Add(suggested);
                return Task.FromResult<string?>(null);
            };

            vm.SelectedScope = vm.Assets.Single(s => s.Folder?.Id == knight.Id);
            await vm.CreateTemplateAsync();
            vm.SelectedScope = null;
            await vm.CreateTemplateAsync();

            Assert.Equal([$"Knight{ProjectViewModel.NameSeparator}", "Template"], offered);
        }
        finally
        {
            Drop(root);
        }
    }

    [Fact]
    public async Task CancellingAnAssetPromptCreatesNothing()
    {
        var root = TempRoot();
        try
        {
            var (vm, project, _, _) = OpenOnDisk(root);
            vm.AskName = (_, _) => Task.FromResult<string?>(null);

            await vm.CreateSheetAsync();
            await vm.CreatePaletteAsync();
            await vm.CreateGradientAsync();
            await vm.CreateTemplateAsync();

            Assert.Null(project.Manifest.Sheets);
            Assert.Empty(project.Palettes);
            Assert.Empty(project.Gradients);
            Assert.DoesNotContain(project.Manifest.Documents, d => d.IsTemplate == true);
        }
        finally
        {
            Drop(root);
        }
    }

    [Fact]
    public void ASheetRowWearsItsDesignation()
    {
        var root = TempRoot();
        try
        {
            var (vm, _, _, sheet) = OpenWithAssets(root);

            var row = vm.Rows.Single(r => r.Sheet?.Id == sheet.Id);
            Assert.Equal("Reference", row.Designation);
            Assert.True(row.HasDesignation);
            Assert.Equal(AssetKinds.GlyphOf(ReferenceScopes.Kind), row.Glyph);
            // Folders and ordinary drawings wear nothing — the word is for
            // assets, which in this fixture are the sheet and the template.
            Assert.All(
                vm.Rows.Where(r => r.Sheet is null && r.Document?.IsTemplate != true),
                r => Assert.False(r.HasDesignation));
        }
        finally
        {
            Drop(root);
        }
    }

    // ---- opening a row: in Lightbox, or on disk ------------------------------------
    //
    // Two gestures rather than one with a guess in it. A document is artwork, so
    // it opens here; a folder is a place, so it opens in the file manager. The
    // reveal is driven through the `RevealOnDisk` seam, which is what makes
    // *which path* assertable without starting a file manager — and which path
    // is precisely what B76 got wrong in the docker, silently, for every folder.

    /// <summary>The window wired the way the main window wires it, plus the two openers.</summary>
    /// <remarks>
    /// Closing is not in the tuple: the tests that care about it set
    /// <c>RequestClose</c> themselves, because a count returned by value would be
    /// a copy and would read as zero however many times the window closed.
    /// </remarks>
    private static (ProjectWindowViewModel Vm, Project P, List<string> Opened,
                    List<string> Sheets, List<string> Revealed) Wired(string root)
    {
        var project = ProjectIo.Create("Production", root);
        var knight = ProjectFolders.Add(project.Manifest, "Knight");
        Add(project, "walk", knight);
        Add(project, "idle", knight);
        ProjectSheets.Add(project, "Knight sheet", knight);
        ProjectIo.Save(project);

        var opened = new List<string>();
        var sheets = new List<string>();
        var revealed = new List<string>();
        var vm = new ProjectWindowViewModel(project)
        {
            OpenDocument = (reference, _) => opened.Add(reference.Name),
            OpenSheet = sheet => sheets.Add(sheet.Name),
            RevealOnDisk = path => { revealed.Add(path); return true; },
        };
        return (vm, project, opened, sheets, revealed);
    }

    [Fact]
    public void ADocumentOpensInLightboxAndTakesTheWindowDownWithIt()
    {
        var root = TempRoot();
        try
        {
            var (vm, _, opened, _, _) = Wired(root);
            var closed = 0;
            vm.RequestClose = () => closed++;

            vm.SetSelection(vm.Rows.Where(r => r.Document?.Name == "walk"));
            vm.OpenSelectedInLightboxCommand.Execute(null);

            Assert.Equal(["walk"], opened);
            // The window is modal on the main window, so a tab opened behind it
            // is a tab nobody can see. Closing is what makes the gesture visible.
            Assert.Equal(1, closed);
            Assert.Equal("Opened it in Lightbox.", vm.Status);
        }
        finally
        {
            Drop(root);
        }
    }

    [Fact]
    public void EveryDocumentInTheSelectionOpens()
    {
        var root = TempRoot();
        try
        {
            var (vm, _, opened, _, _) = Wired(root);
            var closed = 0;
            vm.RequestClose = () => closed++;

            // The folder is in the selection too, and is skipped rather than
            // refused: selecting a sequence and asking for its drawings is an
            // ordinary thing to do.
            vm.SetSelection(vm.Rows.Where(r => r.IsFolder || r.Document is not null));
            vm.OpenSelectedInLightboxCommand.Execute(null);

            output.WriteLine(string.Join(", ", opened));
            Assert.Equal(["idle", "walk"], opened.Order());
            Assert.Equal(1, closed);
            Assert.Contains("2 documents", vm.Status);
        }
        finally
        {
            Drop(root);
        }
    }

    [Fact]
    public void ASheetInTheSelectionOpensThroughItsOwnOpener()
    {
        var root = TempRoot();
        try
        {
            var (vm, _, opened, sheets, _) = Wired(root);

            vm.SetSelection(vm.Rows.Where(r => r.Sheet is not null));
            vm.OpenSelectedInLightboxCommand.Execute(null);

            Assert.Equal(["Knight sheet"], sheets);
            Assert.Empty(opened);
        }
        finally
        {
            Drop(root);
        }
    }

    [Fact]
    public void AFolderOnItsOwnOpensNothingAndSaysWhereToLook()
    {
        var root = TempRoot();
        try
        {
            var (vm, _, opened, _, _) = Wired(root);
            var closed = 0;
            vm.RequestClose = () => closed++;

            vm.SetSelection(vm.Rows.Where(r => r.IsFolder));
            vm.OpenSelectedInLightboxCommand.Execute(null);

            Assert.Empty(opened);
            // And the window stays up, or the sentence goes with it.
            Assert.Equal(0, closed);
            Assert.Contains("file manager", vm.Status);
        }
        finally
        {
            Drop(root);
        }
    }

    [Fact]
    public void ADocumentMissingFromDiskIsReportedAndTheWindowStays()
    {
        var root = TempRoot();
        try
        {
            var (vm, project, opened, _, _) = Wired(root);
            var closed = 0;
            vm.RequestClose = () => closed++;

            // Both the cache and the file, or LoadDocument answers from memory.
            var walk = project.Manifest.Documents.Single(d => d.Name == "walk");
            project.Loaded.Remove(walk.Id);
            File.Delete(project.PathOf(walk));

            vm.SetSelection(vm.Rows.Where(r => r.Document is not null));
            vm.OpenSelectedInLightboxCommand.Execute(null);

            // The one that is there still opens — but closing would take the
            // sentence about the other one with it, and the artist would be left
            // with fewer tabs than rows and no reason why.
            Assert.Equal(["idle"], opened);
            Assert.Equal(0, closed);
            Assert.Contains("walk", vm.Status);
            Assert.Contains("missing from disk", vm.Status);
        }
        finally
        {
            Drop(root);
        }
    }

    [Fact]
    public void AFolderRevealsItsOwnDirectoryRatherThanTheProjectRoot()
    {
        var root = TempRoot();
        try
        {
            var (vm, _, _, _, revealed) = Wired(root);

            vm.SetSelection(vm.Rows.Where(r => r.IsFolder));
            vm.RevealSelectedCommand.Execute(null);

            // B76's shape: every folder row resolved to the project root, so
            // "show me this folder" showed a different one and said nothing.
            var expected = Path.Combine(Path.GetFullPath(root), "knight");
            output.WriteLine($"revealed {revealed.Single()}, wanted {expected}");
            Assert.Equal(expected, revealed.Single());
            Assert.Contains("Knight", vm.Status);
        }
        finally
        {
            Drop(root);
        }
    }

    [Fact]
    public void ADocumentRevealsItsFileAndNothingElse()
    {
        var root = TempRoot();
        try
        {
            var (vm, project, _, _, revealed) = Wired(root);
            var walk = project.Manifest.Documents.Single(d => d.Name == "walk");

            vm.SetSelection(vm.Rows.Where(r => r.Document?.Name == "walk"));
            vm.RevealSelectedCommand.Execute(null);

            Assert.Equal(Path.GetFullPath(project.PathOf(walk)), revealed.Single());
        }
        finally
        {
            Drop(root);
        }
    }

    [Fact]
    public void RevealingASelectionOpensOneFileManagerAndSaysWhichRow()
    {
        var root = TempRoot();
        try
        {
            var (vm, _, _, _, revealed) = Wired(root);

            vm.SetSelection(vm.Rows.Where(r => r.Document is not null));
            vm.RevealSelectedCommand.Execute(null);

            // Every other command here is a bulk edit; this one is deliberately
            // not. Five rows would mean five file manager windows.
            Assert.Single(revealed);
            output.WriteLine(vm.Status);
            Assert.Contains("first of 2 selected", vm.Status);
        }
        finally
        {
            Drop(root);
        }
    }

    [Fact]
    public void TheProjectFolderIsReachableWhateverIsSelected()
    {
        var root = TempRoot();
        try
        {
            var (vm, _, _, _, revealed) = Wired(root);

            vm.SetSelection(vm.Rows.Where(r => r.Document?.Name == "walk"));
            vm.RevealProjectFolderCommand.Execute(null);

            Assert.Equal(root, revealed.Single());
            Assert.Contains("Production", vm.Status);
        }
        finally
        {
            Drop(root);
        }
    }

    [Fact]
    public void ARowPointingOutsideTheProjectFallsBackToTheProjectFolder()
    {
        var root = TempRoot();
        try
        {
            var (vm, project, _, _, revealed) = Wired(root);
            // The manifest is plain JSON a person or an agent can edit, and this
            // is what an edited one looks like. The containment check lives in
            // ProjectIo.ResolveInProject; what this pins is that the window asks
            // it rather than combining the path itself.
            project.Manifest.Documents.Single(d => d.Name == "walk").Path = "../../../Documents/walk.json";
            vm.Rebuild();

            vm.SetSelection(vm.Rows.Where(r => r.Document?.Name == "walk"));
            vm.RevealSelectedCommand.Execute(null);

            Assert.Equal(root, revealed.Single());
        }
        finally
        {
            Drop(root);
        }
    }

    [Fact]
    public void TheAssetsTabOpensAndRevealsTheSameRows()
    {
        var root = TempRoot();
        try
        {
            var (vm, _, opened, _, revealed) = Wired(root);

            // Its project row is the project's own folder — the one place the
            // Structure tab has no row for.
            vm.RevealScope(vm.Assets.First(s => s.IsProject));
            Assert.Equal(root, revealed.Single());

            vm.OpenScopeInLightbox(vm.Assets.First(s => s.Document?.Name == "idle"));
            Assert.Equal(["idle"], opened);
        }
        finally
        {
            Drop(root);
        }
    }

    [Fact]
    public void AFileManagerThatWillNotStartIsReportedRatherThanSilent()
    {
        var root = TempRoot();
        try
        {
            var (vm, _, _, _, _) = Wired(root);
            // FileReveal never throws — a desktop with no file manager
            // configured is a bad afternoon, not a reason to fall over — so
            // false is the only report there is, and it has to reach the artist.
            vm.RevealOnDisk = _ => false;

            vm.RevealProjectFolderCommand.Execute(null);

            Assert.Equal("Could not open the file manager.", vm.Status);
        }
        finally
        {
            Drop(root);
        }
    }
}

/// <summary>
/// The same failure as B163, asked of every window rather than of one.
/// </summary>
/// <remarks>
/// A static field initialiser that throws is invisible until somebody opens that
/// window: nothing references the type at startup, the compiler is happy, and the
/// crash is a <c>TypeInitializationException</c> from a click. Running every
/// window's class constructor costs milliseconds and needs no UI thread, so the
/// next one is caught by a suite nobody had to remember to extend.
/// </remarks>
public sealed class WindowInitialiserTests(ITestOutputHelper output)
{
    [Fact]
    public void EveryWindowsStaticInitialiserRuns()
    {
        var windows = typeof(ProjectWindow).Assembly
            .GetTypes()
            .Where(t => t is { IsAbstract: false, IsGenericTypeDefinition: false }
                        && typeof(Window).IsAssignableFrom(t))
            .OrderBy(t => t.FullName, StringComparer.Ordinal)
            .ToList();

        output.WriteLine($"{windows.Count} windows: {string.Join(", ", windows.Select(t => t.Name))}");
        Assert.NotEmpty(windows);

        var broken = new List<string>();
        foreach (var window in windows)
        {
            try
            {
                RuntimeHelpers.RunClassConstructor(window.TypeHandle);
            }
            catch (Exception ex)
            {
                broken.Add($"{window.Name}: {(ex.InnerException ?? ex).Message}");
            }
        }

        Assert.Empty(broken);
    }
}
