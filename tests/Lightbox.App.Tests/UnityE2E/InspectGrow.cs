// Not compiled into the test assembly (see the csproj). Run inside the Unity
// Editor by `unity command script eval --file`, from UnityLinkEndToEndTests
// (Q315, a sheet that starts empty and grows): what Unity holds for the grown
// sheet, as JSON. Every sprite with the file id a clip or prefab points at,
// its spriteID, rect, pivot and pixels as Unity loaded them; the clip's keys
// and what it plays frame by frame; and which sprite the reference prefab
// holds, if there is one yet.
//
// No backslash anywhere in this file: the CLI's eval mangles escapes.
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.U2D.Sprites;
using UnityEngine;

var args = File.ReadAllLines("Temp/lightbox-e2e-params.txt")
    .Where(l => l.Contains('=')).ToDictionary(l => l.Substring(0, l.IndexOf('=')), l => l.Substring(l.IndexOf('=') + 1));
var png = args["png"];
var clipPath = args["clip"];
var quote = ((char)34).ToString();
string Q(string s) => quote + (s ?? "") + quote;
string F(float f) => f.ToString("R", CultureInfo.InvariantCulture);

// The sheet is made unreadable, as a game's should be; reading its pixels the
// way Unity loaded them needs it readable, so the probe makes it so. That has
// Unity write the .meta in its own form, which the next growth then has to
// read: a harder test than leaving Lightbox's text in place.
var importer = (TextureImporter)AssetImporter.GetAtPath(png);
if (!importer.isReadable)
{
    importer.isReadable = true;
    importer.SaveAndReimport();
}
var tex = AssetDatabase.LoadAssetAtPath<Texture2D>(png);
var pixels = tex.GetPixels32();

var factories = new SpriteDataProviderFactories();
factories.Init();
var provider = factories.GetSpriteEditorDataProviderFromObject(importer);
provider.InitSpriteEditorDataProvider();
var spriteIds = provider.GetSpriteRects().ToDictionary(r => r.name, r => r.spriteID.ToString());

var rows = new List<string>();
foreach (var s in AssetDatabase.LoadAllAssetsAtPath(png).OfType<Sprite>()
             .OrderBy(s => int.Parse(s.name.Substring(s.name.LastIndexOf('_') + 1), CultureInfo.InvariantCulture)))
{
    AssetDatabase.TryGetGUIDAndLocalFileIdentifier(s, out string _, out long fileId);
    var r = s.rect;
    // FNV-1a over the cell as Unity loaded it; a transparent pixel hashes as
    // clear whatever colour the importer bled into it.
    var hash = 2166136261u;
    for (var y = (int)r.y; y < (int)(r.y + r.height); y++)
    for (var x = (int)r.x; x < (int)(r.x + r.width); x++)
    {
        var c = pixels[y * tex.width + x];
        if (c.a == 0) c = default;
        foreach (var b in new[] { c.r, c.g, c.b, c.a }) hash = (hash ^ b) * 16777619u;
    }
    rows.Add("{" + $"{Q("name")}:{Q(s.name)},{Q("fileId")}:{Q(fileId.ToString(CultureInfo.InvariantCulture))}," +
             $"{Q("spriteID")}:{Q(spriteIds.TryGetValue(s.name, out var id) ? id : "")}," +
             $"{Q("rect")}:[{F(r.x)},{F(r.y)},{F(r.width)},{F(r.height)}]," +
             $"{Q("pivot")}:[{F(s.pivot.x / r.width)},{F(s.pivot.y / r.height)}],{Q("hash")}:{Q(hash.ToString("x8"))}" + "}");
}

var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(clipPath);
var binding = AnimationUtility.GetObjectReferenceCurveBindings(clip).Single();
var keys = AnimationUtility.GetObjectReferenceCurve(clip, binding)
    .Select(k => "{" + $"{Q("time")}:{F(k.time)},{Q("sprite")}:{Q((k.value as Sprite)?.name)}" + "}").ToList();

// What the clip shows, frame by frame, sampled the way the Animation window previews it.
var probe = new GameObject("lightbox-e2e-sample");
var started = !AnimationMode.InAnimationMode();
var shown = new List<string>();
try
{
    var renderer = probe.AddComponent<SpriteRenderer>();
    probe.AddComponent<Animator>();
    if (started) AnimationMode.StartAnimationMode();
    var frames = Mathf.RoundToInt(clip.length * clip.frameRate);
    for (var f = 0; f < frames; f++)
    {
        AnimationMode.BeginSampling();
        AnimationMode.SampleAnimationClip(probe, clip, (f + 0.5f) / clip.frameRate);
        AnimationMode.EndSampling();
        shown.Add(Q(renderer.sprite == null ? "" : renderer.sprite.name));
    }
}
finally
{
    if (started && AnimationMode.InAnimationMode()) AnimationMode.StopAnimationMode();
    Object.DestroyImmediate(probe);
}

var held = "";
var heldFileId = "";
if (args.TryGetValue("prefab", out var prefabPath) && AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath) is { } prefab)
{
    var sprite = prefab.GetComponent<SpriteRenderer>().sprite;
    held = sprite == null ? "(missing)" : sprite.name;
    if (sprite != null && AssetDatabase.TryGetGUIDAndLocalFileIdentifier(sprite, out string _, out long heldId))
        heldFileId = heldId.ToString(CultureInfo.InvariantCulture);
}

return "{" + $"{Q("texture")}:" + "{" + $"{Q("width")}:{tex.width},{Q("height")}:{tex.height},{Q("guid")}:{Q(AssetDatabase.AssetPathToGUID(png))}" + "}," +
       $"{Q("sprites")}:[{string.Join(",", rows)}],{Q("keys")}:[{string.Join(",", keys)}]," +
       $"{Q("length")}:{F(clip.length)},{Q("frameRate")}:{F(clip.frameRate)},{Q("loop")}:{(clip.isLooping ? "true" : "false")}," +
       $"{Q("sampled")}:[{string.Join(",", shown)}],{Q("held")}:{Q(held)},{Q("heldFileId")}:{Q(heldFileId)}" + "}";
