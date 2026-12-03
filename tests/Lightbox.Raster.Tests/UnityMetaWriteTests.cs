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
        var written = UnityTextureMetaWriter.WithSprites(SingleMeta(Texture), "t.png.meta", "hero", Two);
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
        Assert.Equal(["hero"], written.Removed);
    }

    /// <summary>
    /// Growing a sheet (Q315) passes every existing sprite back at its own rect
    /// with the new cells after it: every old sprite must keep its name and both
    /// ids, so a clip or a prefab pointing at it still finds it.
    /// </summary>
    [Fact]
    public void Growing_a_sheet_keeps_every_sprite_its_name_and_ids_and_mints_new_ones()
    {
        var first = UnityTextureMetaWriter.WithSprites(MultipleMeta(Texture, 100), "t.png.meta", "hero",
            [new UnitySpriteRect("hero_0", 0, 0, 32, 32, 0.5, 0)]);
        var before = Read(first.Text).Slices.Single();
        string SpriteIdOf(string text, string name) => text.Split('\n')
            .SkipWhile(l => l != $"      name: {name}").First(l => l.StartsWith("      spriteID: ", StringComparison.Ordinal))[16..];
        var spriteId0 = SpriteIdOf(first.Text, "hero_0");

        var grown = UnityTextureMetaWriter.WithSprites(first.Text, "t.png.meta", "hero",
        [
            new UnitySpriteRect("hero_0", 0, 0, 32, 32, 0.5, 0),
            new UnitySpriteRect("hero_1", 32, 0, 32, 32, 0.5, 0),
            new UnitySpriteRect("hero_2", 0, 32, 32, 32, 0.5, 0),
        ]);
        var after = Read(grown.Text).Slices;
        Assert.Empty(Read(grown.Text).Problems);

        Assert.Equal(["hero_0"], grown.Kept);
        Assert.Equal(["hero_1", "hero_2"], grown.Added);
        Assert.Empty(grown.Removed);
        Assert.Equal(before, after[0]);
        Assert.Equal(spriteId0, SpriteIdOf(grown.Text, "hero_0"));
        Assert.Equal(3, after.Select(s => s.InternalId).Distinct().Count());
        Assert.Equal(3, new[] { "hero_0", "hero_1", "hero_2" }.Select(n => SpriteIdOf(grown.Text, n)).Distinct().Count());
    }

    /// <summary>
    /// Ids in the form Unity 6 writes them: an <c>internalID</c> that is a
    /// non-zero 32-bit number (Unity's own sprites in the end-to-end fixture
    /// are, for example, -2049958510) and a <c>spriteID</c> of 32 lower-case hex digits.
    /// </summary>
    [Fact]
    public void A_minted_sprite_id_is_in_the_form_Unity_writes()
    {
        var cells = Enumerable.Range(0, 4).Select(i => new UnitySpriteRect($"hero_{i}", i % 2 * 32, i / 2 * 32, 32, 32, 0.5, 0)).ToArray();
        var written = UnityTextureMetaWriter.WithSprites(MultipleMeta(Texture, 100), "t.png.meta", "hero", cells);
        foreach (var s in Read(written.Text).Slices)
        {
            Assert.NotEqual(0, s.InternalId);
            Assert.InRange(s.InternalId, int.MinValue, int.MaxValue);
        }
        var spriteIds = written.Text.Split('\n').Where(l => l.StartsWith("      spriteID: ", StringComparison.Ordinal)).Select(l => l[16..]).ToList();
        Assert.Equal(4, spriteIds.Count);
        Assert.All(spriteIds, id => Assert.Matches("^[0-9a-f]{32}$", id));
    }

    [Fact]
    public void Everything_but_the_slicing_comes_back_byte_for_byte()
    {
        var before = MultipleMeta(Texture, 32, new Sprite("hero_0", 111, 0, 0, 32, 32));
        var written = UnityTextureMetaWriter.WithSprites(before, "t.png.meta", "hero", Two).Text;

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
    public void A_new_cell_takes_the_identity_of_the_old_sprite_it_overlaps_so_clips_still_show_that_figure()
    {
        // Q316. A clip names a sprite by id. Re-slicing must keep each id on
        // the same figure, wherever the new reading order puts it: here the
        // old hero_9 is the new second cell, and keeps its name and id.
        var before = MultipleMeta(Texture, 32,
            new Sprite("hero_9", 9999, 0, 32, 32, 32),
            new Sprite("hero_0", 4242, 32, 30, 30, 34),
            new Sprite("hero_5", 5555, 0, 0, 64, 8));
        var written = UnityTextureMetaWriter.WithSprites(before, "t.png.meta", "hero", Two);
        var meta = Read(written.Text);

        Assert.Equal(["hero_9", "hero_0"], written.Sprites.Select(s => s.Name));
        Assert.Equal([9999L, 4242L], meta.Slices.Select(s => s.InternalId));
        Assert.Contains("      spriteID: 0123456789abcdef0123456789abcdef\n", written.Text);
        Assert.Equal(["hero_9", "hero_0"], written.Kept);
        Assert.Empty(written.Added);
        Assert.Equal(["hero_5"], written.Removed);
    }

    [Fact]
    public void A_cell_over_no_old_sprite_gets_a_name_no_old_sprite_had()
    {
        // Reusing a removed sprite's name for another drawing would read, in
        // Unity's list, as the same sprite moved.
        var before = MultipleMeta(Texture, 32, new Sprite("hero_0", 4242, 0, 0, 8, 8));
        var written = UnityTextureMetaWriter.WithSprites(before, "t.png.meta", "hero", Two);

        Assert.Equal(["hero_1", "hero_2"], written.Sprites.Select(s => s.Name));
        Assert.Equal(["hero_0"], written.Removed);
        Assert.DoesNotContain(4242L, Read(written.Text).Slices.Select(s => s.InternalId));
    }

    [Fact]
    public void Ids_an_older_importer_kept_in_its_name_table_are_matched_and_the_table_retired()
    {
        // internalID: 0 on the sprite, the id in internalIDToNameTable: how a
        // project upgraded from an older Unity holds them. Unread, every clip
        // on the sheet would lose every frame with no warning.
        var before = MultipleMeta(Texture, 32, new Sprite("hero_0", 0, 0, 32, 32, 32))
            .Replace("  internalIDToNameTable: []\n",
                "  internalIDToNameTable:\n  - first:\n      213: 21300000\n    second: hero_0\n" +
                "  - first:\n      213: 21300002\n    second: hero_7\n");
        var written = UnityTextureMetaWriter.WithSprites(before, "t.png.meta", "hero", Two);
        var meta = Read(written.Text);

        Assert.Equal(21300000, meta.Slices.Single(s => s.Name == "hero_0").InternalId);
        Assert.Equal(["hero_0"], written.Kept);
        Assert.Contains("  internalIDToNameTable: []\n", written.Text);
        Assert.DoesNotContain(21300002L, meta.Slices.Select(s => s.InternalId));
    }

    [Fact]
    public void A_single_sprite_texture_says_its_one_sprite_goes()
    {
        var written = UnityTextureMetaWriter.WithSprites(SingleMeta(Texture), "t.png.meta", "hero", Two);

        Assert.Equal(["hero"], written.Removed);
        Assert.DoesNotContain(21300000L, Read(written.Text).Slices.Select(s => s.InternalId));
    }

    [Fact]
    public void A_meta_with_both_kinds_of_line_ending_keeps_each_line_s_own()
    {
        var lines = SingleMeta(Texture).Split('\n');
        var mixed = string.Join("", lines.Select((l, i) => i == lines.Length - 1 ? l : l + (i % 2 == 0 ? "\r\n" : "\n")));
        var written = UnityTextureMetaWriter.WithSprites(mixed, "t.png.meta", "hero", Two).Text;

        string Head(string text) => text[..text.IndexOf("  spriteMode:", StringComparison.Ordinal)];
        Assert.Equal(Head(mixed), Head(written));
        Assert.Equal(2, Read(written).Slices.Count);
    }

    [Fact]
    public void Windows_line_endings_stay_windows_line_endings()
    {
        var before = SingleMeta(Texture).Replace("\n", "\r\n");
        var written = UnityTextureMetaWriter.WithSprites(before, "t.png.meta", "hero", Two).Text;

        Assert.DoesNotContain("\n", written.Replace("\r\n", ""));
        Assert.Equal(2, Read(written).Slices.Count);
    }

    [Fact]
    public void The_same_slicing_writes_the_same_file()
    {
        Assert.Equal(
            UnityTextureMetaWriter.WithSprites(SingleMeta(Texture), "t", "hero", Two).Text,
            UnityTextureMetaWriter.WithSprites(SingleMeta(Texture), "t", "hero", Two).Text);
    }

    [Theory]
    [InlineData("fileFormatVersion: 2\nguid: 00000000000000000000000000000007\nNativeFormatImporter:\n  mainObjectFileID: 0\n")]
    [InlineData("fileFormatVersion: 2\nguid: 00000000000000000000000000000007\nTextureImporter:\n  spriteMode: 1\n  textureType: 8\n")]
    public void A_meta_that_is_not_a_texture_with_a_sprite_sheet_is_refused(string text)
    {
        Assert.Throws<FormatException>(() => UnityTextureMetaWriter.WithSprites(text, "t.png.meta", "hero", Two));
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
            UnityTextureMetaWriter.WithSprites(SingleMeta(Texture), "t", "hero", [new UnitySpriteRect(name, 0, 0, 8, 8, 0.5, 0)]));
    }

    [Fact]
    public void Two_sprites_of_one_name_are_refused()
    {
        Assert.Throws<FormatException>(() => UnityTextureMetaWriter.WithSprites(SingleMeta(Texture), "t", "hero",
            [new UnitySpriteRect("a", 0, 0, 8, 8, 0.5, 0), new UnitySpriteRect("a", 8, 0, 8, 8, 0.5, 0)]));
    }
}
