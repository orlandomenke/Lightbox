// Not compiled into the test assembly (see the csproj). Run inside the Unity
// Editor by `unity command script eval --file`, from UnityLinkEndToEndTests:
// a prefab whose SpriteRenderer points at one sliced sprite — what a game
// holds on to, and what a re-import must not cut loose.
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

var args = File.ReadAllLines("Temp/lightbox-e2e-params.txt")
    .Where(l => l.Contains('=')).ToDictionary(l => l[..l.IndexOf('=')], l => l[(l.IndexOf('=') + 1)..]);
var sprite = AssetDatabase.LoadAllAssetsAtPath(args["png"]).OfType<Sprite>().Single(s => s.name == args["sprite"]);
var go = new GameObject("Holder");
go.AddComponent<SpriteRenderer>().sprite = sprite;
PrefabUtility.SaveAsPrefabAsset(go, args["prefab"]);
Object.DestroyImmediate(go);
return "referenced " + sprite.name;
