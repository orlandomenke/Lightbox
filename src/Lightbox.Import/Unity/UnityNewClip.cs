using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Lightbox.Import.Unity;

/// <summary>What a new game clip is made with.</summary>
/// <param name="Name">The clip's and the sheet's file name, without extension.</param>
/// <param name="PivotX">Normalised within a cell, from the left.</param>
/// <param name="PivotY">Normalised within a cell, from the bottom (Unity's).</param>
public sealed record UnityNewClipSpec(string Name, int CellWidth, int CellHeight, double SampleRate, bool Loop,
    double PivotX, double PivotY, double PixelsPerUnit = 100);

/// <summary>The four files a new game clip starts as.</summary>
public sealed record UnityNewClipFiles(byte[] Png, string TextureMeta, string Anim, string AnimMeta);

/// <summary>
/// The files of a game clip that starts empty (Q315): a sheet of one
/// transparent cell, its <c>.meta</c> ready to take sprites, a sprite clip with
/// one blank key, and the clip's <c>.meta</c>.
/// </summary>
/// <remarks>
/// <para>
/// The shapes are learned from Unity's manual and from text Unity 6 wrote in
/// the owner's own end-to-end fixture project (L1), and written fresh here. The
/// texture's settings are Unity's defaults for a sprite, except three that
/// growing needs: no power-of-two rescaling (a rescaled sheet moves every rect),
/// a maximum size of 16384 so a tall sheet is not downscaled, and Multiple
/// sprite mode.
/// </para>
/// <para>
/// The clip has one blank key rather than none, so Unity and the link's scan
/// both list it as a sprite clip from the start, and growth only ever edits
/// keys that are there (<c>UnityAnimWriter</c>).
/// </para>
/// </remarks>
public static class UnityNewClip
{
    /// <summary>
    /// What a sheet made by New game clip carries in its <c>.meta</c>'s
    /// <c>userData</c>, which Unity keeps and leaves to tools: growth requires
    /// it, so only a sheet this made can grow (Q318).
    /// </summary>
    public const string SheetMarker = "lightbox-new-game-clip";

    /// <summary>The fastest rate a new clip may have; past this a key is shorter than a display refresh can show.</summary>
    public const double MaxSampleRate = 240;

    // Windows keeps these names for devices, whatever the extension.
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>Why <paramref name="name"/> cannot name a new clip, or null.</summary>
    public static string? NameProblem(string name)
    {
        if (name.Length == 0) return "a clip needs a name";
        if (name.Length > 64) return "a clip's name is at most 64 characters";
        if (!UnityTextureMetaWriter.IsSafeName(name) || name.EndsWith('.'))
            return "a clip's name may use letters, digits, spaces, _ - . ( ) and must start with a letter, a digit or _";
        if (Reserved.Contains(name.Split('.')[0])) return $"{name} is a name Windows keeps for a device";
        return null;
    }

    /// <exception cref="ArgumentException">A name, cell, rate or guid no clip can have.</exception>
    public static UnityNewClipFiles Make(UnityNewClipSpec spec, string textureGuid, string animGuid)
    {
        if (NameProblem(spec.Name) is { } problem) throw new ArgumentException(problem, nameof(spec));
        _ = UnityGridSheet.For(spec.CellWidth, spec.CellHeight);
        if (!double.IsFinite(spec.SampleRate) || spec.SampleRate <= 0 || spec.SampleRate > MaxSampleRate)
            throw new ArgumentOutOfRangeException(nameof(spec), $"a clip's rate is above 0 and at most {MaxSampleRate} fps");
        if (!double.IsFinite(spec.PivotX) || !double.IsFinite(spec.PivotY) || spec.PivotX is < 0 or > 1 || spec.PivotY is < 0 or > 1)
            throw new ArgumentOutOfRangeException(nameof(spec), "a new clip's pivot lies within its cell");
        if (!double.IsFinite(spec.PixelsPerUnit) || spec.PixelsPerUnit <= 0)
            throw new ArgumentOutOfRangeException(nameof(spec), "pixels per unit must be above 0");
        if (!UnityAnimReader.IsGuid(textureGuid) || !UnityAnimReader.IsGuid(animGuid) || textureGuid != textureGuid.ToLowerInvariant()
            || animGuid != animGuid.ToLowerInvariant() || textureGuid == animGuid)
            throw new ArgumentException("two different guids of 32 lower-case hex digits", nameof(textureGuid));

        return new UnityNewClipFiles(EmptySheet(spec.CellWidth, spec.CellHeight), TextureMeta(spec, textureGuid), Anim(spec), AnimMeta(animGuid));
    }

    /// <summary>
    /// A new asset guid as Unity writes them, 32 lower-case hex digits, that
    /// <paramref name="taken"/> says no asset in the project has.
    /// </summary>
    public static string NewGuid(Func<string, bool> taken, Func<Guid>? source = null)
    {
        source ??= Guid.NewGuid;
        for (var i = 0; i < 64; i++)
        {
            var g = source().ToString("N");
            if (!taken(g)) return g;
        }
        throw new InvalidOperationException("no unused guid found");
    }

    private static string F(double v) => (v == 0 ? 0 : v).ToString("R", CultureInfo.InvariantCulture);

    private static byte[] EmptySheet(int w, int h)
    {
        using var ms = new MemoryStream();
        using (var writer = new PngRowWriter(ms, w, h))
        {
            var row = new byte[w * 4];
            for (var y = 0; y < h; y++) writer.WriteRow(row);
            writer.Finish();
        }
        return ms.ToArray();
    }

    /// <summary>The sheet-level sprite id Unity writes under <c>spriteSheet</c>; from the guid, so the same clip writes the same file.</summary>
    private static string SheetSpriteId(string guid) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{guid}/sheet")).AsSpan(0, 16));

    private static string TextureMeta(UnityNewClipSpec s, string guid)
    {
        var platform = string.Concat(new[] { "DefaultTexturePlatform", "Standalone" }.Select(target =>
            $"  - serializedVersion: 4\n    buildTarget: {target}\n    maxTextureSize: {UnityGridSheet.MaxTextureSide}\n" +
            "    resizeAlgorithm: 0\n    textureFormat: -1\n    textureCompression: 1\n    compressionQuality: 50\n" +
            "    crunchedCompression: 0\n    allowsAlphaSplitting: 0\n    overridden: 0\n    ignorePlatformSupport: 0\n" +
            "    androidETC2FallbackOverride: 0\n    forceMaximumCompressionQuality_BC6H_BC7: 0\n"));
        return
            "fileFormatVersion: 2\n" +
            $"guid: {guid}\n" +
            "TextureImporter:\n" +
            "  internalIDToNameTable: []\n" +
            "  externalObjects: {}\n" +
            "  serializedVersion: 13\n" +
            "  mipmaps:\n" +
            "    mipMapMode: 0\n    enableMipMap: 0\n    sRGBTexture: 1\n    linearTexture: 0\n    fadeOut: 0\n" +
            "    borderMipMap: 0\n    mipMapsPreserveCoverage: 0\n    alphaTestReferenceValue: 0.5\n" +
            "    mipMapFadeDistanceStart: 1\n    mipMapFadeDistanceEnd: 3\n" +
            "  bumpmap:\n" +
            "    convertToNormalMap: 0\n    externalNormalMap: 0\n    heightScale: 0.25\n    normalMapFilter: 0\n    flipGreenChannel: 0\n" +
            "  isReadable: 0\n  streamingMipmaps: 0\n  streamingMipmapsPriority: 0\n  vTOnly: 0\n  ignoreMipmapLimit: 0\n" +
            "  grayScaleToAlpha: 0\n  generateCubemap: 6\n  cubemapConvolution: 0\n  seamlessCubemap: 0\n" +
            "  textureFormat: 1\n" +
            $"  maxTextureSize: {UnityGridSheet.MaxTextureSide}\n" +
            "  textureSettings:\n" +
            "    serializedVersion: 2\n    filterMode: 1\n    aniso: 1\n    mipBias: 0\n    wrapU: 1\n    wrapV: 1\n    wrapW: 1\n" +
            "  nPOTScale: 0\n  lightmap: 0\n  compressionQuality: 50\n" +
            "  spriteMode: 2\n  spriteExtrude: 1\n  spriteMeshType: 1\n  alignment: 9\n" +
            $"  spritePivot: {{x: {F(s.PivotX)}, y: {F(s.PivotY)}}}\n" +
            $"  spritePixelsToUnits: {F(s.PixelsPerUnit)}\n" +
            "  spriteBorder: {x: 0, y: 0, z: 0, w: 0}\n  spriteGenerateFallbackPhysicsShape: 1\n" +
            "  alphaUsage: 1\n  alphaIsTransparency: 1\n  spriteTessellationDetail: -1\n" +
            "  textureType: 8\n  textureShape: 1\n  singleChannelComponent: 0\n  flipbookRows: 1\n  flipbookColumns: 1\n" +
            "  maxTextureSizeSet: 0\n  compressionQualitySet: 0\n  textureFormatSet: 0\n  ignorePngGamma: 0\n" +
            "  applyGammaDecoding: 0\n  swizzle: 50462976\n  cookieLightType: 0\n" +
            "  platformSettings:\n" + platform +
            "  spriteSheet:\n" +
            "    serializedVersion: 2\n" +
            "    sprites: []\n" +
            "    outline: []\n    customData: \n    physicsShape: []\n    bones: []\n" +
            $"    spriteID: {SheetSpriteId(guid)}\n" +
            "    internalID: 0\n    vertices: []\n    indices: \n    edges: []\n    weights: []\n" +
            "    secondaryTextures: []\n    spriteCustomMetadata:\n      entries: []\n" +
            "    nameFileIdTable: {}\n" +
            "  mipmapLimitGroupName: \n  pSDRemoveMatte: 0\n" + $"  userData: {SheetMarker}\n" + "  assetBundleName: \n  assetBundleVariant: \n";
    }

    private static string Anim(UnityNewClipSpec s) =>
        "%YAML 1.1\n" +
        "%TAG !u! tag:unity3d.com,2011:\n" +
        "--- !u!74 &7400000\n" +
        "AnimationClip:\n" +
        "  m_ObjectHideFlags: 0\n  m_CorrespondingSourceObject: {fileID: 0}\n  m_PrefabInstance: {fileID: 0}\n  m_PrefabAsset: {fileID: 0}\n" +
        $"  m_Name: {s.Name}\n" +
        "  serializedVersion: 8\n  m_Legacy: 0\n  m_Compressed: 0\n  m_UseHighQualityCurve: 1\n" +
        "  m_RotationCurves: []\n  m_CompressedRotationCurves: []\n  m_EulerCurves: []\n  m_PositionCurves: []\n" +
        "  m_ScaleCurves: []\n  m_FloatCurves: []\n" +
        "  m_PPtrCurves:\n" +
        "  - serializedVersion: 2\n" +
        "    curve:\n" +
        "    - time: 0\n" +
        "      value: {fileID: 0}\n" +
        "    attribute: m_Sprite\n    path: \n    classID: 212\n    script: {fileID: 0}\n    flags: 2\n" +
        $"  m_SampleRate: {F(s.SampleRate)}\n" +
        "  m_WrapMode: 0\n" +
        "  m_Bounds:\n    m_Center: {x: 0, y: 0, z: 0}\n    m_Extent: {x: 0, y: 0, z: 0}\n" +
        "  m_ClipBindingConstant:\n" +
        "    genericBindings:\n" +
        "    - serializedVersion: 2\n      path: 0\n      attribute: 0\n      script: {fileID: 0}\n      typeID: 212\n" +
        "      customType: 23\n      isPPtrCurve: 1\n      isIntCurve: 0\n      isSerializeReferenceCurve: 0\n      metaData: 0\n" +
        "    pptrCurveMapping:\n" +
        "    - {fileID: 0}\n" +
        "  m_AnimationClipSettings:\n" +
        "    serializedVersion: 2\n    m_AdditiveReferencePoseClip: {fileID: 0}\n    m_AdditiveReferencePoseTime: 0\n" +
        "    m_StartTime: 0\n" +
        $"    m_StopTime: {UnityAnimWriter.Time(1 / s.SampleRate)}\n" +
        "    m_OrientationOffsetY: 0\n    m_Level: 0\n    m_CycleOffset: 0\n    m_HasAdditiveReferencePose: 0\n" +
        $"    m_LoopTime: {(s.Loop ? 1 : 0)}\n" +
        "    m_LoopBlend: 0\n    m_LoopBlendOrientation: 0\n    m_LoopBlendPositionY: 0\n    m_LoopBlendPositionXZ: 0\n" +
        "    m_KeepOriginalOrientation: 0\n    m_KeepOriginalPositionY: 1\n    m_KeepOriginalPositionXZ: 0\n" +
        "    m_HeightFromFeet: 0\n    m_Mirror: 0\n" +
        "  m_EditorCurves: []\n  m_EulerEditorCurves: []\n  m_HasGenericRootTransform: 0\n  m_HasMotionFloatCurves: 0\n" +
        "  m_Events: []\n";

    private static string AnimMeta(string guid) =>
        "fileFormatVersion: 2\n" +
        $"guid: {guid}\n" +
        "NativeFormatImporter:\n" +
        "  externalObjects: {}\n" +
        "  mainObjectFileID: 7400000\n" +
        "  userData: \n  assetBundleName: \n  assetBundleVariant: \n";
}
