// Not compiled into the test assembly (see the csproj). Run inside the Unity
// Editor by `unity command script eval --file`, from UnityLinkEndToEndTests:
// what the shipped importer left behind, as JSON — every sprite's id as the
// Sprite Editor's data provider holds it and the file id references use, every
// .anim in the folder with its GUID, each clip's keys in time order, and which
// sprite the reference prefab points at.
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.U2D.Sprites;
using UnityEngine;

var args = File.ReadAllLines("Temp/lightbox-e2e-params.txt")
    .Where(l => l.Contains('=')).ToDictionary(l => l[..l.IndexOf('=')], l => l[(l.IndexOf('=') + 1)..]);
var png = args["png"];
var dir = png.Substring(0, png.LastIndexOf('/'));

// No backslash anywhere in this file: the CLI's eval mangles escapes. Names
// here are sprite and asset names, which hold no quote.
var quote = ((char)34).ToString();
string Q(string s) => quote + (s ?? "") + quote;

var importer = (TextureImporter)AssetImporter.GetAtPath(png);
var factories = new SpriteDataProviderFactories();
factories.Init();
var provider = factories.GetSpriteEditorDataProviderFromObject(importer);
provider.InitSpriteEditorDataProvider();
var ids = provider.GetSpriteRects().ToDictionary(r => r.name, r => r.spriteID.ToString());

var rows = new List<string>();
foreach (var s in AssetDatabase.LoadAllAssetsAtPath(png).OfType<Sprite>()
             .OrderBy(s => int.Parse(s.name.Substring(s.name.LastIndexOf('_') + 1))))
{
    AssetDatabase.TryGetGUIDAndLocalFileIdentifier(s, out string _, out long fileId);
    rows.Add($"{{\"name\":{Q(s.name)},\"spriteID\":{Q(ids.TryGetValue(s.name, out var id) ? id : "")},\"fileId\":\"{fileId}\"}}");
}

// Every clip in the folder, each with its keys in time order: a duplicate
// made beside the first is reported with what it plays.
var anims = new List<string>();
foreach (var g in AssetDatabase.FindAssets("t:AnimationClip", new[] { dir }))
{
    var path = AssetDatabase.GUIDToAssetPath(g);
    var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(path);
    var keys = new List<string>();
    foreach (var b in AnimationUtility.GetObjectReferenceCurveBindings(clip))
        foreach (var k in AnimationUtility.GetObjectReferenceCurve(clip, b))
            keys.Add(Q((k.value as Sprite)?.name));
    anims.Add("{\"path\":" + Q(path) + ",\"guid\":" + Q(g) + ",\"keys\":[" + string.Join(",", keys) + "]}");
}

var held = "";
var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(args["prefab"]);
if (prefab != null) held = prefab.GetComponent<SpriteRenderer>().sprite?.name ?? "(missing)";

return "{\"sprites\":[" + string.Join(",", rows) + "],\"anims\":[" + string.Join(",", anims)
    + "],\"held\":" + Q(held) + "}";
