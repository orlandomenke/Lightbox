using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lightbox.App.Rendering;
using Lightbox.App.ViewModels;
using Lightbox.Core.Documents;
using SkiaSharp;

namespace Lightbox.App.Tests;

/// <summary>
/// Locked guides say they are locked (Q323, Q324).
/// </summary>
/// <remarks>
/// The owner reported that guides "could not be selected or moved". They were
/// locked: Move and the Arrow pressed on them and nothing happened, nothing on
/// screen said why, and the switch was under Edit while the owner looked under
/// Guides.
/// </remarks>
[Collection("BrushState")]
public class GuideLockVisibleTests(ITestOutputHelper output) : BrushStateIsolated
{
    private static (Views.MainWindow Window, MainViewModel Vm, CanvasControl Canvas) Open()
    {
        var window = new Views.MainWindow { Width = 1400, Height = 900 };
        window.Show();
        Pump(window);
        var vm = (MainViewModel)window.DataContext!;
        vm.NewDocument(new NewDocumentSettings("Guides", 800, 600, 12, 72, "#ffffff", false));
        Pump(window);
        return (window, vm, window.GetVisualDescendants().OfType<CanvasControl>().First());
    }

    private static void Pump(Layoutable? settle = null)
    {
        Dispatcher.UIThread.RunJobs();
        settle?.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact]
    public void PressingALockedGuideSaysTheGuidesAreLocked()
    {
        var (window, vm, canvas) = Open();
        vm.AddGuide(GuideKind.Line, 0, 100);
        vm.ActiveTool = ToolId.Move;
        vm.Workspace.GuidesLocked = true;
        Pump(window);

        var (vx, vy) = canvas.DocToView(200, 100);
        var at = canvas.TranslatePoint(new Point(vx, vy), window)!.Value;
        window.MouseMove(at, RawInputModifiers.None);
        window.MouseDown(at, MouseButton.Left, RawInputModifiers.None);
        window.MouseUp(at, MouseButton.Left, RawInputModifiers.None);
        Pump(window);

        output.WriteLine($"status: {vm.AiStatus}");
        Assert.Contains("locked", vm.AiStatus, StringComparison.OrdinalIgnoreCase);
        // Both menus, because the lock is in both (Q323) and the owner hunted for it in one.
        Assert.Contains("View ▸ Guides ▸ Lock guides", vm.AiStatus);
        Assert.Contains("Edit ▸ Lock guides", vm.AiStatus);
        Assert.Contains("Ctrl+Alt+;", vm.AiStatus);
        Assert.DoesNotContain("Oem", vm.AiStatus);
        Assert.Equal(100, vm.Guides[0].Y);
    }

    /// <summary>The key is the one the artist bound, not the one the message was written with.</summary>
    [AvaloniaFact]
    public void AReboundLockKeyIsTheOneTheStatusAndMenusName()
    {
        var (window, vm, canvas) = Open();
        var lockKey = window.ShortcutsForTests.Definitions.Single(d => d.Id == "canvas.lockGuides");
        lockKey.Current = new KeyGesture(Key.L, KeyModifiers.Control | KeyModifiers.Shift);
        window.ShowGuideGestures();
        vm.AddGuide(GuideKind.Line, 0, 100);
        vm.ActiveTool = ToolId.Move;
        vm.Workspace.GuidesLocked = true;
        Pump(window);

        var (vx, vy) = canvas.DocToView(200, 100);
        var at = canvas.TranslatePoint(new Point(vx, vy), window)!.Value;
        window.MouseDown(at, MouseButton.Left, RawInputModifiers.None);
        window.MouseUp(at, MouseButton.Left, RawInputModifiers.None);
        Pump(window);

        output.WriteLine($"status: {vm.AiStatus}");
        Assert.Contains("Ctrl+Shift+L", vm.AiStatus);
        Assert.DoesNotContain("Ctrl+Alt+;", vm.AiStatus);
        var items = window.GetLogicalDescendants().OfType<MenuItem>().Where(m => m.Header as string == "Lock guides").ToList();
        Assert.Equal(2, items.Count);
        Assert.All(items, m => Assert.Equal(lockKey.Current, m.InputGesture));
    }

    [AvaloniaFact]
    public void PressingOffAGuideSaysNothingAboutTheLock()
    {
        var (window, vm, canvas) = Open();
        vm.AddGuide(GuideKind.Line, 0, 100);
        vm.ActiveTool = ToolId.Move;
        vm.Workspace.GuidesLocked = true;
        Pump(window);
        var before = vm.AiStatus;

        var (vx, vy) = canvas.DocToView(200, 300);
        var at = canvas.TranslatePoint(new Point(vx, vy), window)!.Value;
        window.MouseDown(at, MouseButton.Left, RawInputModifiers.None);
        window.MouseUp(at, MouseButton.Left, RawInputModifiers.None);
        Pump(window);

        Assert.DoesNotContain("locked", vm.AiStatus ?? "", StringComparison.OrdinalIgnoreCase);
        output.WriteLine($"status before {before}, after {vm.AiStatus}");
    }

    [AvaloniaFact]
    public void LockedGuidesAreDrawnLockedWhateverTheTool()
    {
        var (window, vm, canvas) = Open();
        vm.AddGuide(GuideKind.Line, 0, 100);
        vm.ActiveTool = ToolId.Brush;
        Pump(window);
        Assert.All(canvas.EmphasisedGuides()!, g => Assert.Equal(GuidePainter.Emphasis.None, g.Emphasis));

        vm.Workspace.GuidesLocked = true;
        Pump(window);
        Assert.All(canvas.EmphasisedGuides()!, g => Assert.Equal(GuidePainter.Emphasis.Locked, g.Emphasis));

        vm.ActiveTool = ToolId.Move;
        Pump(window);
        Assert.All(canvas.EmphasisedGuides()!, g => Assert.Equal(GuidePainter.Emphasis.Locked, g.Emphasis));
    }

    /// <summary>
    /// Quieter than scenery and broken into dashes: legible as a lock, never louder than the rig at rest.
    /// </summary>
    [AvaloniaFact]
    public void ALockedLineIsDashedAndQuieterThanTheRigAtRest()
    {
        static (int Lit, int MaxAlpha) Row(GuidePainter.Emphasis emphasis)
        {
            using var bmp = new SKBitmap(new SKImageInfo(200, 40, SKColorType.Rgba8888, SKAlphaType.Premul));
            using var canvas = new SKCanvas(bmp);
            canvas.Clear(SKColors.Transparent);
            GuidePainter.Paint(canvas, [new GuidePainter.Line(0, 0, 20, 0, [0.0], Emphasis: emphasis)], null, 200, 40, 1f);
            canvas.Flush();
            int lit = 0, max = 0;
            for (var x = 0; x < 200; x++)
            {
                var a = bmp.GetPixel(x, 20).Alpha;
                if (a > 0) lit++;
                max = Math.Max(max, a);
            }
            return (lit, max);
        }

        var rest = Row(GuidePainter.Emphasis.None);
        var locked = Row(GuidePainter.Emphasis.Locked);
        output.WriteLine($"at rest: {rest.Lit} lit, max alpha {rest.MaxAlpha}; locked: {locked.Lit} lit, max alpha {locked.MaxAlpha}");
        Assert.True(locked.Lit > 0, "a locked guide is not drawn at all");
        Assert.True(locked.Lit < rest.Lit * 0.8, "a locked guide is not broken into dashes");
        Assert.True(locked.MaxAlpha < rest.MaxAlpha, "a locked guide is not quieter than the rig at rest");
    }

    [AvaloniaFact]
    public void TheGuidesMenuCarriesShowAndLock()
    {
        var (window, vm, _) = Open();
        var guides = window.GetLogicalDescendants().OfType<MenuItem>()
            .First(m => m.Header as string == "Guides");
        var headers = guides.Items.OfType<MenuItem>().Select(m => m.Header as string).ToList();
        output.WriteLine(string.Join(" | ", headers));
        var show = guides.Items.OfType<MenuItem>().Single(m => m.Header as string == "Show guides");
        var lockItem = guides.Items.OfType<MenuItem>().Single(m => m.Header as string == "Lock guides");

        vm.Workspace.GuidesLocked = true;
        vm.Workspace.GuidesVisible = false;
        Pump(window);
        Assert.True(lockItem.IsChecked);
        Assert.False(show.IsChecked);

        // Q323: still under Edit too, bound to the same switch, and every copy shows its key.
        foreach (var header in new[] { "Show guides", "Lock guides" })
        {
            var copies = window.GetLogicalDescendants().OfType<MenuItem>().Where(m => m.Header as string == header).ToList();
            Assert.Equal(2, copies.Count);
            Assert.All(copies, m => Assert.NotNull(m.InputGesture));
            Assert.All(copies, m => Assert.False(string.IsNullOrEmpty(ToolTip.GetTip(m) as string)));
        }
    }
}
