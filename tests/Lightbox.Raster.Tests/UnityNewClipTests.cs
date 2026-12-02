using Lightbox.Import.Unity;

namespace Lightbox.Raster.Tests;

/// <summary>
/// The four files a new game clip starts as (Q315): an empty sheet, its
/// <c>.meta</c> ready for sprites, a sprite clip with one blank key, and its
/// <c>.meta</c>. Each must read back through the same readers the link opens
/// clips with, and take the writers growth uses.
/// </summary>
public class UnityNewClipTests
{
    private static readonly string Png = UnityFixture.Guid(0xA1);
    private static readonly string Anim = UnityFixture.Guid(0xB2);

    private static UnityNewClipSpec Spec(string name = "Walk") => new(name, 32, 48, 12, Loop: true, PivotX: 0.5, PivotY: 0);

    [Fact]
    public void The_sheet_is_one_transparent_cell_and_its_meta_a_sprite_sheet_with_no_sprites()
    {
        var files = UnityNewClip.Make(Spec(), Png, Anim);

        using (var stream = new MemoryStream(files.Png))
        using (var rows = PngRows.Open(stream, "Walk.png"))
        {
            Assert.Equal((32, 48), (rows.Width, rows.Height));
            Assert.True(rows.HasAlpha);
            var row = new byte[32 * 4];
            for (var y = 0; y < 48; y++)
            {
                Assert.True(rows.ReadRow(row));
                Assert.True(row.All(b => b == 0));
            }
        }

        var meta = UnityTextureMetaReader.Read(files.TextureMeta, "Walk.png.meta", "Walk", 32, 48);
        Assert.Equal(Png, meta.Guid);
        Assert.Equal(UnityTextureMeta.ModeMultiple, meta.SpriteMode);
        Assert.Empty(meta.Slices);
        Assert.Empty(meta.Problems);
        Assert.Equal(100, meta.PixelsPerUnit);
        Assert.Contains("\n  textureType: 8\n", files.TextureMeta);
        // Sprites need a texture Unity does not rescale to a power of two.
        Assert.Contains("\n  nPOTScale: 0\n", files.TextureMeta);
        // The mark growth requires (Q318), where Unity keeps a tool's own data.
        Assert.Contains($"\n  userData: {UnityNewClip.SheetMarker}\n", files.TextureMeta);
    }

    [Fact]
    public void The_clip_is_a_sprite_clip_with_one_blank_key_at_the_rate_asked_for()
    {
        var files = UnityNewClip.Make(Spec(), Png, Anim);
        var clip = UnityAnimReader.Read(files.Anim, "Walk.anim");

        Assert.Equal("Walk", clip.Name);
        Assert.Equal(12, clip.SampleRate);
        Assert.True(clip.Loop);
        var track = Assert.Single(clip.Tracks);
        Assert.Equal(("", 212), (track.Path, track.ClassId));
        var key = Assert.Single(track.Keys);
        Assert.Equal(0, key.Time);
        Assert.Null(key.Sprite);
        Assert.Equal([new UnityExposure(0, 1, null)], UnityClipTiming.Exposures(track, clip.SampleRate, clip.StopTime).Exposures);
        Assert.Contains($"guid: {Anim}\n", files.AnimMeta);
        Assert.Contains("mainObjectFileID: 7400000\n", files.AnimMeta);
    }

    [Fact]
    public void Growth_can_write_sprites_into_the_new_meta()
    {
        var files = UnityNewClip.Make(Spec(), Png, Anim);
        var written = UnityTextureMetaWriter.WithSprites(files.TextureMeta, "Walk.png.meta", "Walk",
            [new UnitySpriteRect("Walk_0", 0, 0, 32, 48, 0.5, 0)]);
        Assert.Equal(["Walk_0"], written.Added);
        Assert.Empty(written.Removed);
        Assert.Single(UnityTextureMetaReader.Read(written.Text, "Walk.png.meta", "Walk", 32, 48).Slices);
    }

    [Fact]
    public void Growth_can_key_new_sprites_into_the_new_clip_with_their_holds()
    {
        var files = UnityNewClip.Make(Spec(), Png, Anim);
        var a = new UnitySpriteRef(Png, 101);
        var b = new UnitySpriteRef(Png, -202);
        var edit = UnityAnimWriter.WithSpriteKeys(files.Anim, "Walk.anim", [new(0, 2, a), new(2, 3, b)]);

        Assert.True(edit.Changed);
        var clip = UnityAnimReader.Read(edit.Text, "Walk.anim");
        Assert.Equal([new UnityExposure(0, 2, a), new UnityExposure(2, 3, b)],
            UnityClipTiming.Exposures(clip.Tracks.Single(), clip.SampleRate, clip.StopTime).Exposures);
        Assert.Contains($"    pptrCurveMapping:\n    - {{fileID: 101, guid: {Png}, type: 3}}\n    - {{fileID: -202, guid: {Png}, type: 3}}\n", edit.Text);
    }

    [Fact]
    public void A_new_asset_guid_is_32_lower_case_hex_digits_and_never_one_the_project_has()
    {
        var taken = new HashSet<string>();
        var queue = new Queue<Guid>([new Guid(UnityFixture.Guid(5)), new Guid(UnityFixture.Guid(6))]);
        taken.Add(UnityFixture.Guid(5));
        var guid = UnityNewClip.NewGuid(g => taken.Contains(g), () => queue.Dequeue());
        Assert.Equal(UnityFixture.Guid(6), guid);
        Assert.Matches("^[0-9a-f]{32}$", UnityNewClip.NewGuid(_ => false));
    }

    [Theory]
    [InlineData("Walk: run")]
    [InlineData("../Walk")]
    [InlineData("")]
    [InlineData(" Walk")]
    [InlineData("Walk\nm_Name: x")]
    public void A_name_that_would_not_read_back_as_itself_is_refused(string name) =>
        Assert.Throws<ArgumentException>(() => UnityNewClip.Make(Spec(name), Png, Anim));

    [Theory]
    [InlineData(0, 12)]
    [InlineData(32, 0)]
    [InlineData(32, double.NaN)]
    [InlineData(32, 1000)]
    public void A_cell_or_rate_no_clip_can_have_is_refused(int cell, double rate) =>
        Assert.ThrowsAny<ArgumentException>(() => UnityNewClip.Make(Spec() with { CellWidth = cell, SampleRate = rate }, Png, Anim));
}
