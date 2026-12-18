using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Lightbox.App.Services;
using Lightbox.App.ViewModels;
using Lightbox.App.Views;
using Lightbox.Import.Unity;
using SkiaSharp;
using static Lightbox.Raster.Tests.UnityFixture;

namespace Lightbox.App.Tests;

/// <summary>
/// Slicing a sheet of the linked game (Q309): Lightbox cuts it, the artist
/// confirms the picture, and only then are the rects and pivots written into
/// the texture's <c>.meta</c>. The sheets here are made up; the real ones are
/// checked by the Unity link's end-to-end run on the owner's disk.
/// </summary>
public class GameSheetSliceTests : BrushStateIsolated
{
    private static readonly string Texture = Guid(9);
    private readonly string _backups = Path.Combine(Path.GetTempPath(), "lightbox-gss-" + System.Guid.NewGuid().ToString("N"));

    public override void Dispose()
    {
        try { Directory.Delete(_backups, recursive: true); } catch (DirectoryNotFoundException) { }
        base.Dispose();
    }

    /// <summary>
    /// Three figures standing on one line, the middle one jumping, on a
    /// transparent 64×32 sheet; or, opaque, the same on a white page.
    /// </summary>
    private static byte[] Fighters(bool opaque = false)
    {
        using var bmp = new SKBitmap(new SKImageInfo(64, 32, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        bmp.Erase(opaque ? SKColors.White : SKColors.Transparent);
        void Figure(int x, int top, int bottom)
        {
            for (var y = top; y < bottom; y++)
            for (var dx = 0; dx < 10; dx++)
                bmp.SetPixel(x + dx, y, new SKColor(150, 60, 20));
        }
        Figure(4, 8, 28);
        Figure(26, 2, 20);   // in the air: its rect ends 8 px above the ground
        Figure(48, 8, 28);
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private static Project Game(bool opaque = false)
    {
        var p = new Project();
        p.Write("Assets/Fighter.png", Fighters(opaque));
        p.Write("Assets/Fighter.png.meta", SingleMeta(Texture));
        return p;
    }

    private static string Meta(Project p) => File.ReadAllText(Path.Combine(p.Root, "Assets", "Fighter.png.meta"));

    // ---- the plan ------------------------------------------------------------------

    [Fact]
    public void A_sheet_is_cut_trimmed_with_its_pivots_on_the_ground_and_written_into_nothing_yet()
    {
        using var p = Game();
        var before = Meta(p);

        var plan = GameSheetSlice.Plan(p.Root, "Assets/Fighter.png");

        Assert.True(plan.CanWrite, plan.Refused);
        Assert.Equal(["Fighter_0", "Fighter_1", "Fighter_2"], plan.Sprites.Select(s => s.Name));
        // Unity's rows count up: the jumping figure's rect, top 2, bottom 20 on a 32-high sheet.
        var jump = plan.Sprites[1];
        Assert.Equal((26, 12, 10, 18), (jump.X, jump.Y, jump.Width, jump.Height));
        Assert.Equal(-8 / 18.0, jump.PivotY, 9);
        Assert.Equal(0, plan.Sprites[0].PivotY);
        Assert.Equal(before, Meta(p));
    }

    [Fact]
    public void A_sheet_with_no_transparency_cannot_be_written()
    {
        using var p = Game(opaque: true);

        var plan = GameSheetSlice.Plan(p.Root, "Assets/Fighter.png");

        Assert.False(plan.CanWrite);
        Assert.Contains("transparen", plan.Refused);
        Assert.Throws<GameWriteBackException>(() => GameSheetSlice.Write(plan, _backups));
    }

    [Fact]
    public void A_sheet_outside_the_game_is_refused()
    {
        using var p = Game();
        Assert.Throws<GameWriteBackException>(() => GameSheetSlice.Plan(p.Root, "../Fighter.png"));
        Assert.Throws<GameWriteBackException>(() => GameSheetSlice.Plan(p.Root, "Assets/Fighter.png.meta"));
    }

    // ---- the write -----------------------------------------------------------------

    [Fact]
    public void The_write_puts_exactly_the_confirmed_slicing_in_the_meta_and_keeps_the_old_one()
    {
        using var p = Game();
        var before = Meta(p);
        var plan = GameSheetSlice.Plan(p.Root, "Assets/Fighter.png");

        var result = GameSheetSlice.Write(plan, _backups);

        var read = UnityTextureMetaReader.Read(Meta(p), "m", "Fighter", 64, 32);
        Assert.Equal(UnityTextureMeta.ModeMultiple, read.SpriteMode);
        Assert.Equal(plan.Sprites.Select(s => (s.Name, s.X, s.Y, s.Width, s.Height, s.PivotX, s.PivotY)),
            read.Slices.Select(s => (s.Name, s.UnityX, s.UnityY, s.Width, s.Height, s.PivotX, s.PivotY)));
        Assert.Equal(before, File.ReadAllText(result.Backup!));
        Assert.StartsWith(_backups, result.Backup);
        Assert.Empty(Directory.GetFiles(Path.Combine(p.Root, "Assets"), "*.lightbox-write", SearchOption.AllDirectories));
    }

    [Fact]
    public void A_meta_changed_since_the_preview_is_not_overwritten()
    {
        // Unity reimporting, or the artist slicing by hand in the Sprite
        // Editor, between the preview and the press.
        using var p = Game();
        var plan = GameSheetSlice.Plan(p.Root, "Assets/Fighter.png");
        var meta = Path.Combine(p.Root, "Assets", "Fighter.png.meta");
        File.AppendAllText(meta, "  userData: changed\n");
        var changed = File.ReadAllText(meta);

        var e = Assert.Throws<GameWriteBackException>(() => GameSheetSlice.Write(plan, _backups));

        Assert.Contains("changed since the preview", e.Message);
        Assert.Equal(changed, File.ReadAllText(meta));
    }

    // ---- the dialog: the artist confirms -------------------------------------------

    private GameSheetSliceDialog Dialog(string? root, string? texture, IUnityEditorLink? unity = null)
    {
        var d = new GameSheetSliceDialog(root, texture) { BackupDirectory = _backups, EditorLink = unity ?? new RecordingEditorLink() };
        d.Show();
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        return d;
    }

    [AvaloniaFact]
    public async Task The_dialog_shows_the_picture_and_writes_only_when_its_button_is_pressed()
    {
        using var p = Game();
        var before = Meta(p);
        var d = Dialog(p.Root, "Assets/Fighter.png");
        await d.Preview();

        Assert.NotNull(d.PictureImage.Source);
        Assert.True(d.WriteButton.IsEnabled, d.StatusText.Text);
        Assert.Equal(5, d.Checks.Count);
        Assert.All(d.Checks, c => Assert.StartsWith("✓", c));
        Assert.Equal(before, Meta(p));

        await d.WriteSlicing();

        Assert.StartsWith("Wrote 3 sprites into Assets/Fighter.png.meta.", d.StatusText.Text);
        Assert.NotEqual(before, Meta(p));
        Assert.False(d.WriteButton.IsEnabled);
        d.Close();
    }

    [AvaloniaFact]
    public async Task Writing_slicing_refreshes_the_open_Unity_Editor_instead_of_waiting_for_focus()
    {
        using var p = Game();
        var unity = new RecordingEditorLink(UnityRefreshOutcome.Refreshed);
        var d = Dialog(p.Root, "Assets/Fighter.png", unity);
        await d.Preview();

        await d.WriteSlicing();

        Assert.Equal([p.Root], unity.Refreshed);
        Assert.Contains(UnityRefresh.Done.Said!, d.StatusText.Text);
        Assert.DoesNotContain("next time it has focus", d.StatusText.Text);
        d.Close();
    }

    [AvaloniaFact]
    public async Task Without_an_Editor_writing_slicing_still_says_Unity_picks_it_up_on_focus()
    {
        using var p = Game();
        var d = Dialog(p.Root, "Assets/Fighter.png", new RecordingEditorLink(UnityRefreshOutcome.NoEditor));
        await d.Preview();

        await d.WriteSlicing();

        Assert.Contains("next time it has focus", d.StatusText.Text);
        d.Close();
    }

    [AvaloniaFact]
    public async Task The_dialog_says_why_a_sheet_cannot_be_written()
    {
        using var p = Game(opaque: true);
        var d = Dialog(p.Root, "Assets/Fighter.png");
        await d.Preview();

        Assert.False(d.WriteButton.IsEnabled);
        Assert.True(d.PlanNotice.IsVisible);
        Assert.Contains("transparen", d.PlanNoticeText.Text);
        d.Close();
    }

    [AvaloniaFact]
    public async Task Without_a_linked_game_the_dialog_says_where_to_link_one()
    {
        var d = Dialog(null, null);
        await d.Preview();

        Assert.False(d.WriteButton.IsEnabled);
        Assert.Contains("Game clips", d.PlanNoticeText.Text);
        d.Close();
    }

    // ---- the agent: a preview, never a write ---------------------------------------

    private static IpcProtocol.Request Req(string op, object? payload = null) => new()
    {
        Op = op,
        Payload = payload is null ? null : JsonSerializer.SerializeToElement(payload, IpcProtocol.Json),
    };

    [AvaloniaFact]
    public async Task An_agent_previews_the_slicing_of_a_sheet_the_game_has_and_writes_nothing()
    {
        using var p = Game();
        var before = Meta(p);
        var vm = new MainViewModel();
        await vm.GameClips.Link(p.Root);
        var api = new IpcDocumentApi(vm);

        var resp = await api.HandleAsync(Req("preview_game_sheet_slicing", new { texture = "Assets/Fighter.png" }));

        Assert.True(resp.Ok, resp.Error);
        var body = resp.Payload!.Value;
        Assert.True(body.GetProperty("canWrite").GetBoolean());
        Assert.Equal(3, body.GetProperty("sprites").GetArrayLength());
        Assert.Equal(5, body.GetProperty("checks").GetArrayLength());
        Assert.False(string.IsNullOrEmpty(body.GetProperty("pngBase64").GetString()));
        Assert.DoesNotContain(p.Root, body.GetRawText(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(before, Meta(p));
    }

    [AvaloniaFact]
    public async Task An_agent_cannot_name_a_sheet_outside_the_linked_game()
    {
        using var p = Game();
        var vm = new MainViewModel();
        await vm.GameClips.Link(p.Root);
        var api = new IpcDocumentApi(vm);

        var resp = await api.HandleAsync(Req("preview_game_sheet_slicing", new { texture = "../../secret.png" }));

        Assert.False(resp.Ok);
        Assert.DoesNotContain(p.Root, resp.Error ?? "", StringComparison.OrdinalIgnoreCase);
    }
}
