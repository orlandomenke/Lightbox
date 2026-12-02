// Not compiled into the test assembly (see the csproj). Run inside the Unity
// Editor by `unity command script eval --file`, from UnityLinkEndToEndTests:
// what Unity itself has loaded for the fixture, as JSON — every sprite's
// slicing and pivot as the importer holds them, its pixels in the texture
// Unity loads, and which sprite each of the clip's keys points at.
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEngine;

// Which sheet and clip: Temp/lightbox-e2e-params.txt, key=value lines.
var args = File.ReadAllLines("Temp/lightbox-e2e-params.txt")
    .Where(l => l.Contains('=')).ToDictionary(l => l[..l.IndexOf('=')], l => l[(l.IndexOf('=') + 1)..]);
var Png = args["png"];
var Clip = args["clip"];

static string F(float f) => f.ToString("R", CultureInfo.InvariantCulture);
static string Hex(Color32 c) => $"#{c.r:x2}{c.g:x2}{c.b:x2}{c.a:x2}";

var importer = (TextureImporter)AssetImporter.GetAtPath(Png);
var tex = AssetDatabase.LoadAssetAtPath<Texture2D>(Png);
var sprites = AssetDatabase.LoadAllAssetsAtPath(Png).OfType<Sprite>()
    .OrderBy(s => int.TryParse(s.name[(s.name.LastIndexOf('_') + 1)..], out var n) ? n : 0).ThenBy(s => s.name).ToArray();
var json = new StringBuilder("{");
json.Append($"\"texture\":{{\"width\":{tex.width},\"height\":{tex.height},\"readable\":{(tex.isReadable ? "true" : "false")},");
json.Append($"\"spriteMode\":\"{importer.spriteImportMode}\",\"ppu\":{F(importer.spritePixelsPerUnit)}}},\"sprites\":[");
var pixels = tex.GetPixels32();
for (var i = 0; i < sprites.Length; i++)
{
    var s = sprites[i];
    var r = s.rect;
    // Colours by count, and an FNV-1a hash of the cell, both read from the
    // texture as Unity loaded it — not from the PNG on disk. A transparent
    // pixel hashes as clear whatever its colour: the importer bleeds colour
    // into transparent pixels (alpha is transparency), across sprite borders,
    // so a redraw of one cell changes its neighbours' invisible RGB.
    var counts = new System.Collections.Generic.Dictionary<string, int>();
    var hash = 2166136261u;
    for (var y = (int)r.y; y < (int)(r.y + r.height); y++)
    for (var x = (int)r.x; x < (int)(r.x + r.width); x++)
    {
        var c = pixels[y * tex.width + x];
        var key = c.a == 0 ? "clear" : Hex(c);
        counts[key] = counts.TryGetValue(key, out var n) ? n + 1 : 1;
        if (c.a == 0) c = default;
        foreach (var b in new[] { c.r, c.g, c.b, c.a }) hash = (hash ^ b) * 16777619u;
    }
    if (i > 0) json.Append(',');
    json.Append($"{{\"name\":\"{s.name}\",\"rect\":[{F(r.x)},{F(r.y)},{F(r.width)},{F(r.height)}],");
    json.Append($"\"pivot\":[{F(s.pivot.x / r.width)},{F(s.pivot.y / r.height)}],\"hash\":\"{hash:x8}\",\"colours\":{{");
    json.Append(string.Join(",", counts.OrderByDescending(kv => kv.Value).Select(kv => $"\"{kv.Key}\":{kv.Value}")));
    json.Append("}}");
}
json.Append("],\"keys\":[");
var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(Clip);
var binding = AnimationUtility.GetObjectReferenceCurveBindings(clip).Single();
json.Append(string.Join(",", AnimationUtility.GetObjectReferenceCurve(clip, binding)
    .Select(k => $"{{\"time\":{F(k.time)},\"sprite\":\"{(k.value as Sprite)?.name}\"}}")));
json.Append("]}");
return json.ToString();
