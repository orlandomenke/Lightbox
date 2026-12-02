// Not compiled into the test assembly (see the csproj). Run inside the Unity
// Editor by `unity command script eval --file`, from UnityLinkEndToEndTests:
// runs the importer Lightbox shipped beside the sheet — LightboxSheetImporter,
// compiled by Unity into the project's own assembly — exactly as its menu
// item would. Found by name, because this script is compiled apart from it.
using System;
using System.IO;
using System.Linq;

var args = File.ReadAllLines("Temp/lightbox-e2e-params.txt")
    .Where(l => l.Contains('=')).ToDictionary(l => l[..l.IndexOf('=')], l => l[(l.IndexOf('=') + 1)..]);
var type = AppDomain.CurrentDomain.GetAssemblies()
    .Select(a => a.GetType("LightboxSheetImporter")).FirstOrDefault(t => t != null);
if (type == null) return "no importer";
type.GetMethod("Import").Invoke(null, new object[] { args["png"] });
return "imported";
