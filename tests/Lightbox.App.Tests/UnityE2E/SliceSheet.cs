// Not compiled into the test assembly (see the csproj). Run inside the Unity
// Editor by `unity command script eval --file`, from UnityLinkEndToEndTests'
// real-sheet run: turns a PNG the test copied into Assets into a sliced sprite
// sheet and a clip keyed to every sprite, the way an artist would in the
// Sprite Editor. The arguments arrive in Temp/lightbox-e2e-params.txt
// (key=value lines): png, clip, and either mode=auto (Unity's Automatic
// slicing) or rects=x,y,w,h;... in Unity's own coordinates (rows count up).
using System.Globalization;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.U2D.Sprites;
using UnityEngine;

var args = File.ReadAllLines("Temp/lightbox-e2e-params.txt")
    .Where(l => l.Contains('=')).ToDictionary(l => l[..l.IndexOf('=')], l => l[(l.IndexOf('=') + 1)..]);
var png = args["png"];
var clipPath = args["clip"];
static string F(float f) => f.ToString("R", CultureInfo.InvariantCulture);

AssetDatabase.ImportAsset(png, ImportAssetOptions.ForceSynchronousImport);
var importer = (TextureImporter)AssetImporter.GetAtPath(png);
importer.textureType = TextureImporterType.Sprite;
importer.spriteImportMode = SpriteImportMode.Multiple;
// Uncompressed: block compression reaches across cell borders, so a redraw of
// one sprite would change its neighbours' pixels in the loaded texture.
importer.textureCompression = TextureImporterCompression.Uncompressed;
importer.mipmapEnabled = false;
importer.isReadable = true;
importer.maxTextureSize = 8192;
importer.SaveAndReimport();
var tex = AssetDatabase.LoadAssetAtPath<Texture2D>(png);

Rect[] found;
if (args.TryGetValue("rects", out var given) && given.Length > 0)
    found = given.Split(';').Select(r => r.Split(',').Select(v => float.Parse(v, CultureInfo.InvariantCulture)).ToArray())
        .Select(v => new Rect(v[0], v[1], v[2], v[3])).ToArray();
else
    found = UnityEditorInternal.InternalSpriteUtility.GenerateAutomaticSpriteRectangles(tex, 4, 0);

// Reading order: top row first, left to right. A rect belongs to the row of
// the first rect whose vertical span it overlaps by half.
var ordered = found.OrderByDescending(r => r.yMax).ThenBy(r => r.x).ToList();
var rows = new System.Collections.Generic.List<System.Collections.Generic.List<Rect>>();
foreach (var r in ordered)
{
    var row = rows.FirstOrDefault(row => Mathf.Min(row[0].yMax, r.yMax) - Mathf.Max(row[0].yMin, r.yMin) >= Mathf.Min(row[0].height, r.height) / 2);
    if (row is null) rows.Add(new() { r });
    else row.Add(r);
}
var rects = rows.SelectMany(row => row.OrderBy(r => r.x)).ToArray();

var name = Path.GetFileNameWithoutExtension(png);
var factory = new SpriteDataProviderFactories();
factory.Init();
var provider = factory.GetSpriteEditorDataProviderFromObject(importer);
provider.InitSpriteEditorDataProvider();
var spriteRects = rects.Select((r, i) => new SpriteRect
{
    name = $"{name}_{i}",
    rect = r,
    alignment = SpriteAlignment.BottomCenter,   // feet on the ground, as an artist sets a character
    pivot = new Vector2(0.5f, 0f),
    spriteID = GUID.Generate(),
}).ToArray();
provider.SetSpriteRects(spriteRects);
provider.GetDataProvider<ISpriteNameFileIdDataProvider>()
    .SetNameFileIdPairs(spriteRects.Select(r => new SpriteNameFileIdPair(r.name, r.spriteID)).ToList());
provider.Apply();
importer.SaveAndReimport();

var sprites = AssetDatabase.LoadAllAssetsAtPath(png).OfType<Sprite>()
    .OrderBy(s => int.Parse(s.name[(s.name.LastIndexOf('_') + 1)..])).ToArray();
var clip = new AnimationClip { frameRate = 12 };
AnimationUtility.SetObjectReferenceCurve(clip, EditorCurveBinding.PPtrCurve("", typeof(SpriteRenderer), "m_Sprite"),
    sprites.Select((s, i) => new ObjectReferenceKeyframe { time = i / 12f, value = s }).ToArray());
AssetDatabase.DeleteAsset(clipPath);
AssetDatabase.CreateAsset(clip, clipPath);
AssetDatabase.SaveAssets();

return "{\"width\":" + tex.width + ",\"height\":" + tex.height + ",\"rects\":["
    + string.Join(",", rects.Select(r => $"[{F(r.x)},{F(r.y)},{F(r.width)},{F(r.height)}]")) + "]}";
