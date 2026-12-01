using Lightbox.Core.Documents;
using Lightbox.Import;
using SkiaSharp;

namespace Lightbox.App.Services;

/// <summary>A Krita file turned into a document, with anything lossy said out loud.</summary>
public sealed record KraImportResult(Doc Document, IReadOnlyList<string> Notes);

/// <summary>
/// Turns a <see cref="KraImage"/> into a Lightbox <see cref="Doc"/>: layers,
/// folders, and every keyframe as a drawing on the timeline.
/// </summary>
/// <remarks>
/// <para>
/// <b>A keyframe is a drawing, and the frames after it hold it.</b> Krita shows
/// a keyframe until the next one; the exposure sheet says the same thing with
/// a drawing in one cel and empty cels after it (<c>Cel.Frame == null</c>). So a
/// drawing held for six frames is one <see cref="Frame"/> and five holds, not
/// six copies, and a cloned frame — one drawing at two places on the timeline —
/// is the same <see cref="Frame"/> in both cels.
/// </para>
/// <para>
/// <b>Pixels arrive as a baseline</b>, the PSD importer's route and its reasons:
/// a canvas-sized <see cref="Frame.PngBase64"/> the artist paints over, with
/// every later mark recorded as a stroke. Drawings are decoded one at a time and
/// encoded straight away, so an animation of two hundred drawings is never two
/// hundred canvases in memory at once.
/// </para>
/// <para>
/// <b>Timing (Q305, answer 2).</b> Every keyframe arrives, wherever it sits; the
/// document runs to the later of Krita's range and its last keyframe, and
/// Krita's range becomes the playback range — absent when it is the whole
/// document, so a file that never narrowed it writes no key.
/// </para>
/// </remarks>
public static class KraDocumentImport
{
    /// <summary>Read a .kra's bytes straight into a new document.</summary>
    /// <exception cref="FormatException">The bytes are not a readable Krita file.</exception>
    /// <exception cref="KraUnsupportedException">It uses things Lightbox cannot represent; all of them are listed.</exception>
    public static KraImportResult Open(byte[] bytes, string? documentName = null)
    {
        using var kra = KraReader.Read(bytes);
        return Build(kra, documentName);
    }

    public static KraImportResult Build(KraImage kra, string? documentName = null)
    {
        var lastKey = kra.PaintLayers().SelectMany(l => l.Keyframes).Select(k => k.Time).DefaultIfEmpty(0).Max();
        var frameCount = Math.Max(lastKey, kra.Range?.To ?? 0) + 1;
        var scene = new Scene
        {
            Name = string.IsNullOrWhiteSpace(documentName) ? (string.IsNullOrWhiteSpace(kra.Name) ? "Imported" : kra.Name) : documentName,
            Width = kra.Width,
            Height = kra.Height,
            Fps = kra.Fps,
            FrameCount = frameCount,
            // Krita's background is an ordinary layer in the file, as a PSD's is.
            TransparentBackground = true,
        };
        if (kra.Range is { } range && (range.From != 0 || range.To != frameCount - 1))
        {
            scene.PlaybackStart = range.From;
            scene.PlaybackEnd = range.To;
        }

        var notes = new List<string>(kra.Notes);
        var cropped = new List<string>();
        var build = new Builder(scene, kra, frameCount, cropped);
        build.Add(kra.Layers, null);
        FolderTree.Settle(scene, null);

        if (cropped.Count > 0)
        {
            notes.Add($"Paint outside the canvas was cropped on {Names(cropped)}.");
        }
        if (scene.Layers.Count == 0)
            throw new FormatException("Krita: the file has no paint layers to open.");

        return new KraImportResult(new Doc
        {
            Scene = scene,
            Palettes = [DocumentFactory.DefaultPalette()],
        }, notes);
    }

    private static string Names(List<string> names) =>
        names.Count <= 3
            ? string.Join(", ", names.Select(n => $"\"{n}\""))
            : $"\"{names[0]}\", \"{names[1]}\" and {names.Count - 2} more layers";

    private sealed class Builder(Scene scene, KraImage kra, int frameCount, List<string> cropped)
    {
        /// <summary>Add nodes, bottom first, inside <paramref name="parent"/> (null for the top level).</summary>
        public void Add(IReadOnlyList<KraNode> nodes, LayerGroup? parent)
        {
            foreach (var node in nodes)
            {
                if (node.Kind == KraNodeKind.Group)
                {
                    var folder = new LayerGroup
                    {
                        Name = string.IsNullOrWhiteSpace(node.Name) ? "Folder" : node.Name,
                        Visible = node.Visible,
                        Locked = node.Locked,
                        Collapsed = node.Collapsed,
                        ParentId = parent?.Id,
                    };
                    scene.LayerGroups.Add(folder);
                    var slot = scene.Layers.Count;
                    Add(node.Children, folder);
                    // A folder with nothing in it keeps its place by naming the
                    // layer above it (Q204), as an empty PSD folder does.
                    if (scene.Layers.Count == slot) Empty.Add((folder, slot));
                    continue;
                }

                var layer = Paint(node);
                layer.GroupId = parent?.Id;
                scene.Layers.Add(layer);
            }

            if (parent is null)
            {
                foreach (var (folder, slot) in Empty)
                    folder.Under = slot < scene.Layers.Count ? scene.Layers[slot].Id : null;
            }
        }

        private List<(LayerGroup Folder, int Slot)> Empty { get; } = [];

        private static int Workers => Math.Clamp(Environment.ProcessorCount / 2, 1, 4);

        private Layer Paint(KraNode node)
        {
            var cels = new List<Cel>(frameCount);
            for (var i = 0; i < frameCount; i++) cels.Add(new Cel());

            // Each distinct drawing once (a clone is one drawing), decoded and
            // encoded in parallel: they share nothing, and each result goes to
            // its own slot, so the document is the same whatever order they
            // finish in. A few at a time, because each holds two canvases.
            var unique = node.Keyframes.Select(k => k.Drawing).Distinct(ReferenceEqualityComparer.Instance)
                .Cast<KraDrawing>().ToList();
            var frames = new Frame[unique.Count];
            var lost = new bool[unique.Count];
            Parallel.For(0, unique.Count, new ParallelOptions { MaxDegreeOfParallelism = Workers },
                i => frames[i] = Drawing(unique[i], node.Transform, out lost[i]));
            var drawings = new Dictionary<KraDrawing, Frame>(ReferenceEqualityComparer.Instance);
            for (var i = 0; i < unique.Count; i++) drawings[unique[i]] = frames[i];
            foreach (var key in node.Keyframes) cels[key.Time].Frame = drawings[key.Drawing];
            if (lost.Any(l => l)) cropped.Add(node.Name);

            return new Layer
            {
                Name = string.IsNullOrWhiteSpace(node.Name) ? "Layer" : node.Name,
                Kind = LayerKind.Painted,
                Visible = node.Visible,
                Locked = node.Locked,
                Opacity = node.Opacity,
                BlendMode = KraBlendMap.For(node.CompositeOp),
                Cels = cels,
            };
        }

        /// <summary>One drawing, decoded, transformed if the layer had a mask, and encoded.</summary>
        private Frame Drawing(KraDrawing drawing, KraTransform? transform, out bool lost)
        {
            lost = false;
            // A blank keyframe is a drawing with nothing on it — it ends the
            // hold before it — rather than a canvas of transparent pixels.
            if (drawing.IsBlank) return new Frame();

            using var pixels = drawing.Decode(out lost);
            var info = new SKImageInfo(kra.Width, kra.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
            using var bitmap = new SKBitmap(info);
            using (var canvas = new SKCanvas(bitmap))
            {
                canvas.Clear(SKColors.Transparent);
                // Drawing the straight-alpha pixels onto a premultiplied surface
                // is where Skia multiplies them, as for a PSD layer.
                using var image = SKImage.FromBitmap(pixels);
                if (transform is { } t)
                {
                    canvas.SetMatrix(new SKMatrix((float)t.A, (float)t.B, (float)t.Tx, (float)t.C, (float)t.D, (float)t.Ty, 0, 0, 1));
                    canvas.DrawImage(image, 0, 0, new SKSamplingOptions(SKCubicResampler.CatmullRom));
                }
                else
                {
                    canvas.DrawImage(image, 0, 0);
                }
            }
            return new Frame { PngBase64 = Lightbox.Raster.PngCodec.Encode(bitmap) };
        }
    }
}

/// <summary>Krita's blend-mode ids as Lightbox's modes.</summary>
/// <remarks>
/// Only ids in <see cref="KraReader.BlendModes"/> reach here — the reader refuses
/// the rest by name — and a test holds the two lists to each other.
/// </remarks>
public static class KraBlendMap
{
    public static LayerBlendMode For(string id) => id switch
    {
        "multiply" => LayerBlendMode.Multiply,
        "screen" => LayerBlendMode.Screen,
        "overlay" => LayerBlendMode.Overlay,
        "darken" => LayerBlendMode.Darken,
        "lighten" => LayerBlendMode.Lighten,
        "dodge" => LayerBlendMode.ColorDodge,
        "burn" => LayerBlendMode.ColorBurn,
        "hard_light" => LayerBlendMode.HardLight,
        "soft_light" => LayerBlendMode.SoftLight,
        "diff" => LayerBlendMode.Difference,
        "exclusion" => LayerBlendMode.Exclusion,
        "hue" => LayerBlendMode.Hue,
        "saturation" => LayerBlendMode.Saturation,
        "color" => LayerBlendMode.Color,
        "luminize" => LayerBlendMode.Luminosity,
        _ => LayerBlendMode.Normal,
    };

    /// <summary>Whether an id has a mapping of its own (for the test that holds the lists together).</summary>
    public static bool Maps(string id) => id == "normal" || For(id) != LayerBlendMode.Normal;
}
