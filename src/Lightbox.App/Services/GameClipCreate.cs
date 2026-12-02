using System.Text;
using Lightbox.Core.Documents;
using Lightbox.Import.Unity;

namespace Lightbox.App.Services;

/// <summary>A new game clip: the folder under <c>Assets/</c> it goes in, forward slashes, and what it is made with.</summary>
public sealed record NewGameClipRequest(string Folder, UnityNewClipSpec Spec);

/// <summary>A clip made, and the document opened on it.</summary>
/// <param name="Created">The four files, relative to the game, in the order they were put in place.</param>
public sealed record NewGameClipResult(Doc Doc, IReadOnlyList<string> Created);

/// <summary>
/// <i>New game clip</i> (Q315): a sprite clip that starts empty in the linked
/// Unity game, and a document to draw it in, whose write-backs grow the sheet.
/// docs/DESIGN-unity-link.md "Growing a sheet that starts empty".
/// </summary>
/// <remarks>
/// <para>
/// Creating files in a game is a trust boundary, so this is as narrow as the
/// write-back beside it: the folder must already exist under <c>Assets/</c>,
/// with no link anywhere on the way; no file is ever replaced; and the four
/// files are staged as hidden names beside their places (Unity ignores a name
/// starting with a dot) and then put in place by renames that refuse to
/// overwrite. The <c>.meta</c> files go first, so Unity never sees a PNG or a
/// clip without its own and mints a guid of its own for it.
/// </para>
/// <para>
/// The artist's press of <b>Create</b> is the OK for these four files; nothing
/// else is written, and no agent can reach it.
/// </para>
/// </remarks>
public static class GameClipCreate
{
    /// <summary>The four files a request would make, relative to the game, in the order they are put in place.</summary>
    public static IReadOnlyList<string> Files(NewGameClipRequest request)
    {
        var folder = request.Folder.Replace('\\', '/').TrimEnd('/');
        var png = $"{folder}/{request.Spec.Name}.png";
        var anim = $"{folder}/{request.Spec.Name}.anim";
        return [png + ".meta", anim + ".meta", png, anim];
    }

    /// <summary>Why the clip cannot be made in <paramref name="root"/>, in a sentence an artist can act on; null when it can.</summary>
    public static string? Problem(string root, NewGameClipRequest request)
    {
        if (GameFolder.Problem(root) is { } refused) return refused;
        if (!Directory.Exists(root) || !UnityProjectScanner.LooksLikeUnityProject(root)) return "the linked folder is not a Unity project";
        if (UnityNewClip.NameProblem(request.Spec.Name) is { } name) return name;
        var folder = request.Folder.Replace('\\', '/').TrimEnd('/');
        if (folder != "Assets" && !folder.StartsWith("Assets/", StringComparison.Ordinal))
            return "a clip goes in a folder under the game's Assets";
        if (folder.Split('/').Any(part => part is "" or "." or ".." || part.StartsWith('.') || part.EndsWith('~')))
            return $"{folder} is not a folder Unity imports";
        if (UnityProjectScanner.Inside(root, folder) is not { } full) return $"{folder} is outside the game";
        if (!Directory.Exists(full)) return $"{folder} does not exist in the game; make it in Unity first";
        if (LinkOnTheWay(root, full)) return $"{folder} is, or is inside, a link; links are not followed";
        foreach (var rel in Files(request))
            if (UnityProjectScanner.Inside(root, rel) is not { } f || File.Exists(f) || Directory.Exists(f))
                return $"{Path.GetFileName(rel)} already exists in {folder}";
        return null;
    }

    /// <summary>Makes the four files and the document.</summary>
    /// <param name="guids">Test seam: where new guids come from.</param>
    /// <exception cref="GameWriteBackException">Why nothing was made; no file is left behind.</exception>
    public static NewGameClipResult Create(string root, NewGameClipRequest request, Func<Guid>? guids = null)
    {
        if (Problem(root, request) is { } problem) throw new GameWriteBackException(problem);
        var spec = request.Spec;
        string texGuid;
        UnityNewClipFiles files;
        try
        {
            var index = UnityProjectScanner.Scan(root);
            bool Taken(string g) => index.AssetPath(g) is not null;
            texGuid = UnityNewClip.NewGuid(Taken, guids);
            var animGuid = UnityNewClip.NewGuid(g => Taken(g) || g == texGuid, guids);
            files = UnityNewClip.Make(spec, texGuid, animGuid);
        }
        catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException or InvalidOperationException or FormatException)
        {
            throw new GameWriteBackException(e.Message, e);
        }

        var rels = Files(request);
        var utf8 = new UTF8Encoding(false);
        var bytes = new[] { utf8.GetBytes(files.TextureMeta), utf8.GetBytes(files.AnimMeta), files.Png, utf8.GetBytes(files.Anim) };
        var places = rels.Select(r => UnityProjectScanner.Inside(root, r)!).ToList();
        var temps = places.Select(f => Path.Combine(Path.GetDirectoryName(f)!, "." + Path.GetFileName(f) + ".lightbox-new")).ToList();
        var created = new List<string>();
        try
        {
            for (var i = 0; i < places.Count; i++)
            {
                GameLinkWriteBack.ClearTemp(temps[i], rels[i]);
                using var fs = new FileStream(temps[i], FileMode.CreateNew, FileAccess.Write, FileShare.None);
                fs.Write(bytes[i]);
                fs.Flush(flushToDisk: true);
            }
            // Again, as late as it can be: a folder swapped for a link since the check.
            if (LinkOnTheWay(root, Path.GetDirectoryName(places[0])!))
                throw new GameWriteBackException($"{request.Folder} became a link; nothing was made");
            for (var i = 0; i < places.Count; i++)
            {
                File.Move(temps[i], places[i], overwrite: false);
                created.Add(rels[i]);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or GameWriteBackException)
        {
            // Take back what was put in place, newest first, and only files this made.
            for (var i = created.Count - 1; i >= 0; i--)
                try { File.Delete(places[i]); }
                catch (Exception d) when (d is IOException or UnauthorizedAccessException) { }
            throw e as GameWriteBackException ?? new GameWriteBackException($"the clip was not made: {e.Message}", e);
        }
        finally
        {
            foreach (var t in temps)
                try { if (File.Exists(t)) File.Delete(t); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }

        return new NewGameClipResult(Document(spec, rels[3], rels[2], texGuid), created);
    }

    /// <summary>
    /// The document a new clip is drawn in: one cell of canvas, a Drawing layer
    /// with one empty drawing for the clip's one blank key, and no placeholder —
    /// there is nothing in the game to show yet.
    /// </summary>
    private static Doc Document(UnityNewClipSpec spec, string clip, string texture, string texGuid)
    {
        var grid = UnityGridSheet.For(spec.CellWidth, spec.CellHeight);
        var first = new Frame();
        var drawing = new Layer { Name = "Drawing", Kind = LayerKind.Painted, Cels = [new Cel { Frame = first }] };
        var scene = new Scene
        {
            Name = spec.Name,
            Width = spec.CellWidth,
            Height = spec.CellHeight,
            Fps = Math.Max(1, (int)Math.Round(spec.SampleRate)),
            FrameCount = 1,
            TransparentBackground = true,
            Pivot = new Pivot { X = UnityClipImport.PivotPixel(spec.PivotX * spec.CellWidth), Y = UnityClipImport.PivotPixel((1 - spec.PivotY) * spec.CellHeight) },
        };
        scene.Layers.Add(drawing);
        var source = new GameSource
        {
            Clip = clip,
            CanvasWidth = spec.CellWidth,
            CanvasHeight = spec.CellHeight,
            Tracks =
            [
                new GameSourceTrack
                {
                    Path = "",
                    DrawingLayerId = drawing.Id,
                    // The clip's one blank key, made for the first drawing:
                    // drawing on it is what gives the clip its first sprite.
                    Frames = [new GameSourceFrame { Start = 0, Length = 1, Drawing = first.Id }],
                },
            ],
            Grid = new GameSourceGrid
            {
                Texture = texGuid,
                TexturePath = texture,
                CellWidth = grid.CellWidth,
                CellHeight = grid.CellHeight,
                Columns = grid.Columns,
                Pivot = [spec.PivotX, spec.PivotY],
            },
        };
        return new Doc
        {
            Scene = scene,
            Palettes = [DocumentFactory.DefaultPalette()],
            ActiveLayerId = drawing.Id,
            GameSource = source,
        };
    }

    private static bool LinkOnTheWay(string root, string full)
    {
        var top = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        for (var d = full; d is not null && d.Length > top.Length; d = Path.GetDirectoryName(d))
            if (UnityProjectScanner.IsLink(d)) return true;
        return false;
    }
}
