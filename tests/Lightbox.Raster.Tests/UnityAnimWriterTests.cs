using System.Text;
using Lightbox.Import.Unity;
using static Lightbox.Raster.Tests.UnityFixture;

namespace Lightbox.Raster.Tests;

/// <summary>
/// Rewriting a clip's sprite keys and nothing else (Q311 stage 1,
/// docs/DESIGN-unity-link.md "Writing timing back"). The writer is reused for
/// adding keys later (Q315), so it is tested on its own, against text in the
/// shape Unity writes, made for this test (S8).
/// </summary>
public class UnityAnimWriterTests
{
    private const string G = "0123456789abcdef0123456789abcdef";

    /// <summary>
    /// The shape Unity 6 writes for a four-key sprite clip at 12 fps, with a
    /// position curve, a float curve, an event and settings that must survive.
    /// The floats are Unity's own spelling of a float32 (0.083333336).
    /// </summary>
    internal static string UnityShaped(string newline = "\n") => string.Join(newline,
        "%YAML 1.1",
        "%TAG !u! tag:unity3d.com,2011:",
        "--- !u!74 &7400000",
        "AnimationClip:",
        "  m_ObjectHideFlags: 0",
        "  m_CorrespondingSourceObject: {fileID: 0}",
        "  m_Name: Run",
        "  serializedVersion: 8",
        "  m_Legacy: 0",
        "  m_Compressed: 0",
        "  m_UseHighQualityCurve: 1",
        "  m_RotationCurves: []",
        "  m_CompressedRotationCurves: []",
        "  m_EulerCurves: []",
        "  m_PositionCurves:",
        "  - curve:",
        "      serializedVersion: 2",
        "      m_Curve:",
        "      - serializedVersion: 3",
        "        time: 0",
        "        value: {x: 0, y: 0, z: 0}",
        "      m_PreInfinity: 2",
        "    path: Shadow",
        "  m_ScaleCurves: []",
        "  m_FloatCurves:",
        "  - serializedVersion: 2",
        "    curve:",
        "      serializedVersion: 2",
        "      m_Curve:",
        "      - serializedVersion: 3",
        "        time: 0.083333336",
        "        value: 1",
        "    attribute: m_Color.a",
        "    path: ",
        "    classID: 212",
        "  m_PPtrCurves:",
        "  - serializedVersion: 2",
        "    curve:",
        "    - time: 0",
        $"      value: {{fileID: -2049958510, guid: {G}, type: 3}}",
        "    - time: 0.083333336",
        $"      value: {{fileID: -699396561, guid: {G}, type: 3}}",
        "    - time: 0.16666667",
        $"      value: {{fileID: -1591757439, guid: {G}, type: 3}}",
        "    - time: 0.25",
        $"      value: {{fileID: 1926982010, guid: {G}, type: 3}}",
        "    attribute: m_Sprite",
        "    path: ",
        "    classID: 212",
        "    script: {fileID: 0}",
        "    flags: 2",
        "  m_SampleRate: 12",
        "  m_WrapMode: 0",
        "  m_Bounds:",
        "    m_Center: {x: 0, y: 0, z: 0}",
        "    m_Extent: {x: 0, y: 0, z: 0}",
        "  m_ClipBindingConstant:",
        "    genericBindings:",
        "    - serializedVersion: 2",
        "      path: 0",
        "      attribute: 0",
        "      typeID: 212",
        "      isPPtrCurve: 1",
        "    pptrCurveMapping:",
        $"    - {{fileID: -2049958510, guid: {G}, type: 3}}",
        $"    - {{fileID: -699396561, guid: {G}, type: 3}}",
        $"    - {{fileID: -1591757439, guid: {G}, type: 3}}",
        $"    - {{fileID: 1926982010, guid: {G}, type: 3}}",
        "  m_AnimationClipSettings:",
        "    serializedVersion: 2",
        "    m_StartTime: 0",
        "    m_StopTime: 0.33333334",
        "    m_LoopTime: 1",
        "    m_KeepOriginalPositionY: 1",
        "  m_EditorCurves: []",
        "  m_HasGenericRootTransform: 0",
        "  m_Events:",
        "  - time: 0.16666667",
        "    functionName: Footstep",
        "    data: left",
        "    objectReferenceParameter: {fileID: 0}",
        "") ;

    private static readonly UnitySpriteRef A = new(G, -2049958510);
    private static readonly UnitySpriteRef B = new(G, -699396561);
    private static readonly UnitySpriteRef C = new(G, -1591757439);
    private static readonly UnitySpriteRef D = new(G, 1926982010);

    private static UnityExposure E(int start, int length, UnitySpriteRef? s) => new(start, length, s);

    private static List<UnityExposure> Read(string text)
    {
        var clip = UnityAnimReader.Read(text, "t");
        return UnityClipTiming.Exposures(clip.Tracks.Single(), clip.SampleRate, clip.StopTime).Exposures.ToList();
    }

    /// <summary>The lines of <paramref name="a"/> that are not in <paramref name="b"/> at the same place, by a plain LCS diff.</summary>
    private static (List<string> Removed, List<string> Added) Diff(string a, string b)
    {
        var x = a.Split('\n');
        var y = b.Split('\n');
        var lcs = new int[x.Length + 1, y.Length + 1];
        for (var i = x.Length - 1; i >= 0; i--)
            for (var j = y.Length - 1; j >= 0; j--)
                lcs[i, j] = x[i] == y[j] ? lcs[i + 1, j + 1] + 1 : Math.Max(lcs[i + 1, j], lcs[i, j + 1]);
        var removed = new List<string>();
        var added = new List<string>();
        int p = 0, q = 0;
        while (p < x.Length && q < y.Length)
        {
            if (x[p] == y[q]) { p++; q++; }
            else if (lcs[p + 1, q] >= lcs[p, q + 1]) removed.Add(x[p++]);
            else added.Add(y[q++]);
        }
        removed.AddRange(x[p..]);
        added.AddRange(y[q..]);
        return (removed, added);
    }

    // ---- unchanged is untouched -------------------------------------------------

    [Fact]
    public void TheSameTimingGivesBackTheSameTextByteForByte()
    {
        var text = UnityShaped();

        var edit = UnityAnimWriter.WithSpriteKeys(text, "t", Read(text));

        Assert.False(edit.Changed);
        Assert.Equal(Encoding.UTF8.GetBytes(text), Encoding.UTF8.GetBytes(edit.Text));
    }

    [Fact]
    public void KeysAHairOffTheGridAreNotAChange()
    {
        // Stored as Unity rounds them, read back on the grid: no change, no rewrite.
        var text = UnityShaped().Replace("time: 0.25\n", "time: 0.2500001\n");

        var edit = UnityAnimWriter.WithSpriteKeys(text, "t", Read(text));

        Assert.False(edit.Changed);
        Assert.Equal(text, edit.Text);
    }

    // ---- what changes, and only that -------------------------------------------

    [Fact]
    public void ASwapChangesOnlyTheTwoKeysValuesAndTheirMapping()
    {
        var text = UnityShaped();

        var edit = UnityAnimWriter.WithSpriteKeys(text, "t", [E(0, 1, A), E(1, 1, C), E(2, 1, B), E(3, 1, D)]);

        Assert.True(edit.Changed);
        Assert.Equal([E(0, 1, A), E(1, 1, C), E(2, 1, B), E(3, 1, D)], Read(edit.Text));
        // A swap keeps the shape, so compare line by line: two key values and
        // two mapping entries differ, nothing else does.
        var (was, now) = (text.Split('\n'), edit.Text.Split('\n'));
        Assert.Equal(was.Length, now.Length);
        var changed = Enumerable.Range(0, was.Length).Where(i => was[i] != now[i]).ToList();
        Assert.Equal(4, changed.Count);
        Assert.All(changed, i => Assert.Matches(@"^\s+(value: |- )\{fileID: -?\d+, guid: [0-9a-f]{32}, type: 3\}$", now[i]));
        Assert.EndsWith("m_StopTime: 0.33333334", text.Split('\n').Single(l => l.Contains("m_StopTime")));
        Assert.Contains("    m_StopTime: 0.33333334\n", edit.Text);
    }

    [Fact]
    public void ALongerHoldMovesTheLaterKeysAndTheStopTimeInUnitysSpelling()
    {
        var text = UnityShaped();

        // A held for three frames instead of one: the clip runs six.
        var edit = UnityAnimWriter.WithSpriteKeys(text, "t", [E(0, 3, A), E(3, 1, B), E(4, 1, C), E(5, 1, D)]);

        Assert.Equal([E(0, 3, A), E(3, 1, B), E(4, 1, C), E(5, 1, D)], Read(edit.Text));
        Assert.Contains("    - time: 0.25\n", edit.Text);           // 3/12
        Assert.Contains("    - time: 0.33333334\n", edit.Text);      // 4/12 as Unity spells a float32
        Assert.Contains("    - time: 0.41666666\n", edit.Text);      // 5/12
        Assert.Contains("    m_StopTime: 0.5\n", edit.Text);
        var (removed, added) = Diff(text, edit.Text);
        Assert.All(removed.Concat(added), l => Assert.Matches(@"^\s+(- time: |m_StopTime: )", l));
    }

    [Fact]
    public void ARemovedDrawingRemovesItsKeyAndItsMappingEntry()
    {
        var text = UnityShaped();

        var edit = UnityAnimWriter.WithSpriteKeys(text, "t", [E(0, 1, A), E(1, 2, B), E(3, 1, D)]);

        Assert.Equal([E(0, 1, A), E(1, 2, B), E(3, 1, D)], Read(edit.Text));
        Assert.DoesNotContain("-1591757439", edit.Text);
        Assert.Contains("    m_StopTime: 0.33333334\n", edit.Text); // same length: left as it was
    }

    [Fact]
    public void ASpriteShownTwiceIsTwoKeysAndTwoMappingEntries()
    {
        var text = UnityShaped();

        var edit = UnityAnimWriter.WithSpriteKeys(text, "t", [E(0, 1, A), E(1, 1, B), E(2, 1, A), E(3, 1, D)]);

        Assert.Equal([E(0, 1, A), E(1, 1, B), E(2, 1, A), E(3, 1, D)], Read(edit.Text));
        var mapping = edit.Text.Split('\n').SkipWhile(l => !l.Contains("pptrCurveMapping:")).Skip(1)
            .TakeWhile(l => l.StartsWith("    - ")).ToList();
        Assert.Equal(4, mapping.Count);
        Assert.Equal(2, mapping.Count(l => l.Contains("-2049958510")));
    }

    [Fact]
    public void ABlankKeyIsWrittenAsUnitysNoSprite()
    {
        var text = UnityShaped();

        var edit = UnityAnimWriter.WithSpriteKeys(text, "t", [E(0, 1, A), E(1, 1, null), E(2, 1, C), E(3, 1, D)]);

        Assert.Equal([E(0, 1, A), E(1, 1, null), E(2, 1, C), E(3, 1, D)], Read(edit.Text));
        Assert.Contains("      value: {fileID: 0}\n", edit.Text);
    }

    // ---- everything else survives -----------------------------------------------

    [Fact]
    public void OtherCurvesEventsAndSettingsSurviveARewrite()
    {
        var text = UnityShaped();
        var before = UnityAnimReader.Read(text, "t");

        var edit = UnityAnimWriter.WithSpriteKeys(text, "t", [E(0, 2, D), E(2, 1, C), E(3, 3, B)]);

        Assert.Equal([E(0, 2, D), E(2, 1, C), E(3, 3, B)], Read(edit.Text));
        var after = UnityAnimReader.Read(edit.Text, "t");
        Assert.Equal(before.Name, after.Name);
        Assert.Equal(before.SampleRate, after.SampleRate);
        Assert.Equal(before.Loop, after.Loop);
        Assert.Equal(before.StartTime, after.StartTime);
        Assert.Equal(before.Skipped, after.Skipped);       // the position and float curves, the event
        // Every line outside the sprite keys, the mapping and the stop time is the same line.
        var (removed, added) = Diff(text, edit.Text);
        Assert.All(removed.Concat(added), l => Assert.Matches(@"^\s+(- time: |value: \{fileID|- \{fileID|m_StopTime: )", l));
        foreach (var keep in new[] { "    path: Shadow", "    attribute: m_Color.a", "        time: 0.083333336", "    functionName: Footstep",
                     "    data: left", "  - time: 0.16666667", "    m_KeepOriginalPositionY: 1", "    flags: 2" })
            Assert.Contains(keep + "\n", edit.Text);
    }

    [Fact]
    public void WindowsLineEndingsStayWindowsLineEndings()
    {
        var text = UnityShaped("\r\n");

        var edit = UnityAnimWriter.WithSpriteKeys(text, "t", [E(0, 1, A), E(1, 1, C), E(2, 1, B), E(3, 1, D)]);

        Assert.True(edit.Changed);
        Assert.DoesNotContain("\n", edit.Text.Replace("\r\n", ""));
        Assert.Equal([E(0, 1, A), E(1, 1, C), E(2, 1, B), E(3, 1, D)], Read(edit.Text));
    }

    [Fact]
    public void AClipWithoutAMappingGetsNoneAdded()
    {
        // The hand-written fixtures, like a very old Unity, have no binding constant.
        var text = Anim("Run", 12, true, 3 / 12.0, [new Track("", new Key(0, G, 1), new Key(1 / 12.0, G, 2), new Key(2 / 12.0, G, 3))]);

        var edit = UnityAnimWriter.WithSpriteKeys(text, "t", [E(0, 1, new(G, 3)), E(1, 1, new(G, 2)), E(2, 1, new(G, 1))]);

        Assert.DoesNotContain("pptrCurveMapping", edit.Text);
        Assert.Equal([E(0, 1, new(G, 3)), E(1, 1, new(G, 2)), E(2, 1, new(G, 1))], Read(edit.Text));
    }

    // ---- what it refuses ---------------------------------------------------------

    [Fact]
    public void AClipDrivingTwoRenderersIsRefusedBecauseItsLengthIsShared()
    {
        var text = Anim("Run", 12, true, 2 / 12.0, [new Track("", new Key(0, G, 1)), new Track("Swoosh", new Key(0, G, 2))]);

        var e = Assert.Throws<FormatException>(() => UnityAnimWriter.WithSpriteKeys(text, "t", [E(0, 2, new(G, 2))]));
        Assert.Contains("renderer", e.Message);
    }

    [Fact]
    public void AnotherObjectReferenceCurveIsRefusedBecauseTheMappingIsShared()
    {
        var text = UnityShaped().Replace("  m_SampleRate: 12\n",
            "  - serializedVersion: 2\n    curve:\n    - time: 0\n      value: {fileID: 2100000, guid: " + G + ", type: 2}\n" +
            "    attribute: m_Materials.Array.data[0]\n    path: \n    classID: 212\n    script: {fileID: 0}\n    flags: 2\n  m_SampleRate: 12\n");

        var e = Assert.Throws<FormatException>(() => UnityAnimWriter.WithSpriteKeys(text, "t", [E(0, 1, B), E(1, 1, A), E(2, 1, C), E(3, 1, D)]));
        Assert.Contains("m_Materials", e.Message);
    }

    // ---- hostile or unexpected layouts (S1): refused, never spliced around ------------

    private static (string Time, string Value)[] KeyPairs() =>
    [
        ("0", $"{{fileID: -2049958510, guid: {G}, type: 3}}"),
        ("0.083333336", $"{{fileID: -699396561, guid: {G}, type: 3}}"),
        ("0.16666667", $"{{fileID: -1591757439, guid: {G}, type: 3}}"),
        ("0.25", $"{{fileID: 1926982010, guid: {G}, type: 3}}"),
    ];

    private static string KeyBlock() => "    curve:\n" + string.Concat(KeyPairs().Select(k => $"    - time: {k.Time}\n      value: {k.Value}\n"));

    public static TheoryData<string, string, string> Layouts() => new()
    {
        // name, what to replace, what with
        { "a flow list of keys", KeyBlock(), "    curve: [" + string.Join(", ", KeyPairs().Select(k => $"{{time: {k.Time}, value: {k.Value}}}")) + "]\n" },
        { "a value wrapped onto two lines", "      value: {fileID: -699396561, guid: " + G + ", type: 3}\n",
            "      value: {fileID: -699396561,\n        guid: " + G + ", type: 3}\n" },
        { "a block-style mapping entry", "    - {fileID: -2049958510, guid: " + G + ", type: 3}\n",
            "    - fileID: -2049958510\n      guid: " + G + "\n      type: 3\n" },
        { "a second m_PPtrCurves", "  m_EditorCurves: []\n", "  m_EditorCurves: []\n  m_PPtrCurves: []\n" },
        { "a fake pptrCurveMapping earlier", "    m_Extent: {x: 0, y: 0, z: 0}\n", "    m_Extent: {x: 0, y: 0, z: 0}\n    pptrCurveMapping: []\n" },
        { "a second m_StopTime", "    m_LoopTime: 1\n", "    m_LoopTime: 1\n    m_StopTime: 9\n" },
        { "a sprite of another reference type", "      value: {fileID: 1926982010, guid: " + G + ", type: 3}\n",
            "      value: {fileID: 1926982010, guid: " + G + ", type: 2}\n" },
    };

    [Theory]
    [MemberData(nameof(Layouts))]
    public void ALayoutThisDoesNotKnowIsRefusedRatherThanSplicedAround(string name, string find, string replace)
    {
        var text = UnityShaped();
        Assert.Contains(find, text);
        var odd = text.Replace(find, replace);

        var e = Assert.ThrowsAny<FormatException>(() => UnityAnimWriter.WithSpriteKeys(odd, "t", [E(0, 1, A), E(1, 1, C), E(2, 1, B), E(3, 2, D)]));
        Assert.False(string.IsNullOrEmpty(e.Message), name);
    }

    [Fact]
    public void ExposuresThatDoNotTileAreRefusedRatherThanWrittenWithGaps()
    {
        Assert.Throws<ArgumentException>(() => UnityAnimWriter.WithSpriteKeys(UnityShaped(), "t", [E(0, 1, A), E(2, 1, B)]));
        Assert.Throws<ArgumentException>(() => UnityAnimWriter.WithSpriteKeys(UnityShaped(), "t", []));
        Assert.Throws<ArgumentException>(() => UnityAnimWriter.WithSpriteKeys(UnityShaped(), "t", [E(0, 0, A)]));
    }
}
