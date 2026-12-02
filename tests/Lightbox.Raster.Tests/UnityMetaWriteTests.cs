using Lightbox.Import.Unity;
using static Lightbox.Raster.Tests.UnityFixture;

namespace Lightbox.Raster.Tests;

/// <summary>
/// Writing a texture's sprite slicing into its <c>.meta</c> (Q309): the one
/// Unity file Lightbox writes, and only the part of it that is the slicing.
/// Everything else in the file is Unity's and must come back byte for byte.
/// </summary>
public class UnityMetaWriteTests
{
    private static readonly string Texture = UnityFixture.Guid(7);

    private static readonly UnitySpriteRect[] Two =
    [
        new("hero_0", 0, 32, 30, 32, 0.5, 0),
        new("hero_1", 32, 30, 28, 34, 0.5, -0.25),
    ];

    private static UnityTextureMeta Read(string text) => UnityTextureMetaReader.Read(text, "t.png.meta", "hero", 64, 64);

    [Fact]
    public void A_texture_never_sliced_becomes_a_sliced_sprite_sheet()
    {
        var written = UnityTextureMetaWriter.WithSprites(SingleMeta(Texture), "t.png.meta", Two);
        var meta = Read(written.Text);

        Assert.Equal(UnityTextureMeta.ModeMultiple, meta.SpriteMode);
        Assert.Empty(meta.Problems);
        Assert.Equal(["hero_0", "hero_1"], meta.Slices.Select(s => s.Name));
        Assert.Equal((32, 30, 28, 34), (meta.Slices[1].UnityX, meta.Slices[1].UnityY, meta.Slices[1].Width, meta.Slices[1].Height));
        Assert.Equal((0.5, -0.25), (meta.Slices[1].PivotX, meta.Slices[1].PivotY));
        Assert.Equal(2, meta.Slices.Select(s => s.InternalId).Distinct().Count());
        Assert.DoesNotContain(0L, meta.Slices.Select(s => s.InternalId));
        Assert.Contains("  textureType: 8\n", written.Text);
        Assert.Contains($"    nameFileIdTable:\n      hero_0: {meta.Slices[0].InternalId}\n", written.Text);
        Assert.Equal(["hero_0", "hero_1"], written.Added);
    }

    [Fact]
    public void Everything_but_the_slicing_comes_back_byte_for_byte()
    {
        var before = MultipleMeta(Texture, 32, new Sprite("hero_0", 111, 0, 0, 32, 32));
        var written = UnityTextureMetaWriter.WithSprites(before, "t.png.meta", Two).Text;

        string Outside(string text)
        {
            var lines = text.Split('\n');
            var start = Array.FindIndex(lines, l => l == "  spriteSheet:");
            var end = Array.FindIndex(lines, start + 1, l => l.Length > 0 && !l.StartsWith("   ", StringComparison.Ordinal));
            return string.Join('\n', lines[..start].Concat(lines[end..]));
        }
        Assert.Equal(Outside(before), Outside(written));
    }

    [Fact]
    public void A_sprite_that_keeps_its_name_keeps_its_ids_so_clips_still_find_it()
    {
        // A clip names a sprite by internal id. Re-slicing a sheet a clip
        // already uses must not cut that thread for the sprites it keeps.
        var before = MultipleMeta(Texture, 32,
            new Sprite("hero_0", 4242, 0, 0, 32, 32),
            new Sprite("hero_9", 9999, 32, 0, 32, 32));
        var written = UnityTextureMetaWriter.WithSprites(before, "t.png.meta", Two);
        var meta = Read(written.Text);

        Assert.Equal(4242, meta.Slices.Single(s => s.Name == "hero_0").InternalId);
        Assert.Contains("      spriteID: 0123456789abcdef0123456789abcdef\n", written.Text);
        Assert.Equal(["hero_0"], written.Kept);
        Assert.Equal(["hero_1"], written.Added);
        Assert.Equal(["hero_9"], written.Removed);
        Assert.DoesNotContain(9999L, meta.Slices.Select(s => s.InternalId));
    }

    [Fact]
    public void Windows_line_endings_stay_windows_line_endings()
    {
        var before = SingleMeta(Texture).Replace("\n", "\r\n");
        var written = UnityTextureMetaWriter.WithSprites(before, "t.png.meta", Two).Text;

        Assert.DoesNotContain("\n", written.Replace("\r\n", ""));
        Assert.Equal(2, Read(written).Slices.Count);
    }

    [Fact]
    public void The_same_slicing_writes_the_same_file()
    {
        Assert.Equal(
            UnityTextureMetaWriter.WithSprites(SingleMeta(Texture), "t", Two).Text,
            UnityTextureMetaWriter.WithSprites(SingleMeta(Texture), "t", Two).Text);
    }

    [Theory]
    [InlineData("fileFormatVersion: 2\nguid: 00000000000000000000000000000007\nNativeFormatImporter:\n  mainObjectFileID: 0\n")]
    [InlineData("fileFormatVersion: 2\nguid: 00000000000000000000000000000007\nTextureImporter:\n  spriteMode: 1\n  textureType: 8\n")]
    public void A_meta_that_is_not_a_texture_with_a_sprite_sheet_is_refused(string text)
    {
        Assert.Throws<FormatException>(() => UnityTextureMetaWriter.WithSprites(text, "t.png.meta", Two));
    }

    [Theory]
    [InlineData("hero: 0")]
    [InlineData("hero\nspriteMode: 1")]
    [InlineData("#hero")]
    [InlineData("")]
    public void A_name_that_would_be_read_back_as_something_else_is_refused(string name)
    {
        // The name comes from a file name, and a file name can say anything.
        Assert.Throws<FormatException>(() =>
            UnityTextureMetaWriter.WithSprites(SingleMeta(Texture), "t", [new UnitySpriteRect(name, 0, 0, 8, 8, 0.5, 0)]));
    }

    [Fact]
    public void Two_sprites_of_one_name_are_refused()
    {
        Assert.Throws<FormatException>(() => UnityTextureMetaWriter.WithSprites(SingleMeta(Texture), "t",
            [new UnitySpriteRect("a", 0, 0, 8, 8, 0.5, 0), new UnitySpriteRect("a", 8, 0, 8, 8, 0.5, 0)]));
    }
}
