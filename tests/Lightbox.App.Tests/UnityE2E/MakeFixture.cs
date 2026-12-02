// Not compiled into the test assembly (see the csproj). Run inside the Unity Editor by `unity command script eval --file` (Roslyn
// script mode), from UnityLinkEndToEndTests. Unity itself authors the fixture:
// the sheet, its slicing and pivots, and the clip whose keys point at the
// sprites. Nothing here is copied from a game (S8); it is rebuilt every run so a
// write-back from the last run never leaks into this one.
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.U2D.Sprites;
using UnityEngine;

const string Dir = "Assets/LightboxE2E";
const string Png = Dir + "/Hero.png";
const string Clip = Dir + "/Run.anim";
const int Cell = 32;

AssetDatabase.DeleteAsset(Dir);
AssetDatabase.CreateFolder("Assets", "LightboxE2E");

// Four cells in a 2x2 grid, each a solid figure on a transparent ground, so a
// pixel that changes can only have come from the write — and a cell offset
// that flipped Unity's bottom-up rows would land in the other row. Every cell
// also carries two pixels a careless encoder would change without anyone
// seeing: a transparent pixel that still has a colour, and a half-transparent
// one. Unity cell i sits at column i % 2, row 1 - i / 2 (rows count up).
var colours = new[]
{
    new Color32(220, 60, 60, 255), new Color32(60, 180, 80, 255),
    new Color32(60, 90, 220, 255), new Color32(230, 200, 40, 255),
};
const int Side = 2 * Cell;
var tex = new Texture2D(Side, Side, TextureFormat.RGBA32, false);
var px = new Color32[Side * Side];
for (var i = 0; i < 4; i++)
{
    var (ox, oy) = (i % 2 * Cell, (1 - i / 2) * Cell);
    for (var y = 2; y < 28; y++)
    for (var x = 8; x < 24; x++)
        px[(oy + y) * Side + ox + x] = colours[i];
    px[(oy + 30) * Side + ox + 1] = new Color32(200, 10, 10, 0);
    px[(oy + 30) * Side + ox + 30] = new Color32(10, 10, 200, 128);
}
tex.SetPixels32(px);
tex.Apply();
File.WriteAllBytes(Png, tex.EncodeToPNG());
Object.DestroyImmediate(tex);
AssetDatabase.ImportAsset(Png, ImportAssetOptions.ForceSynchronousImport);

var importer = (TextureImporter)AssetImporter.GetAtPath(Png);
importer.textureType = TextureImporterType.Sprite;
importer.spriteImportMode = SpriteImportMode.Multiple;
importer.spritePixelsPerUnit = Cell;
importer.filterMode = FilterMode.Point;
importer.textureCompression = TextureImporterCompression.Uncompressed;
importer.mipmapEnabled = false;
importer.isReadable = true;   // so the check below reads the texture Unity loads
importer.alphaIsTransparency = true;   // the default for sprites, said out loud: it bleeds colour into clear pixels
importer.SaveAndReimport();

// Sliced through the Sprite Editor's own data provider, as the Sprite Editor
// window does. Hero_2's pivot is deliberately off-centre: a write that
// rewrote the slicing would most likely reset it.
var factory = new SpriteDataProviderFactories();
factory.Init();
var provider = factory.GetSpriteEditorDataProviderFromObject(importer);
provider.InitSpriteEditorDataProvider();
var rects = Enumerable.Range(0, 4).Select(i => new SpriteRect
{
    name = $"Hero_{i}",
    rect = new Rect(i % 2 * Cell, (1 - i / 2) * Cell, Cell, Cell),
    alignment = SpriteAlignment.Custom,
    pivot = i == 2 ? new Vector2(0.25f, 0.125f) : new Vector2(0.5f, 0f),
    spriteID = GUID.Generate(),
}).ToArray();
provider.SetSpriteRects(rects);
provider.GetDataProvider<ISpriteNameFileIdDataProvider>()
    .SetNameFileIdPairs(rects.Select(r => new SpriteNameFileIdPair(r.name, r.spriteID)).ToList());
provider.Apply();
importer.SaveAndReimport();

// A 12 fps run cycle keyed the way the Animation window keys dropped sprites.
var sprites = AssetDatabase.LoadAllAssetsAtPath(Png).OfType<Sprite>().OrderBy(s => s.name).ToArray();
if (sprites.Length != 4) throw new System.Exception($"Expected 4 sprites after slicing, found {sprites.Length}.");
var clip = new AnimationClip { frameRate = 12 };
var binding = EditorCurveBinding.PPtrCurve("", typeof(SpriteRenderer), "m_Sprite");
AnimationUtility.SetObjectReferenceCurve(clip, binding,
    sprites.Select((s, i) => new ObjectReferenceKeyframe { time = i / 12f, value = s }).ToArray());
var settings = AnimationUtility.GetAnimationClipSettings(clip);
settings.loopTime = true;
AnimationUtility.SetAnimationClipSettings(clip, settings);
AssetDatabase.CreateAsset(clip, Clip);
AssetDatabase.SaveAssets();

return $"{Png}: {sprites.Length} sprites; {Clip}: {clip.length}s at {clip.frameRate} fps";
