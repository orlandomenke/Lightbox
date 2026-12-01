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
/// every later mark recorded as a stroke.
/// </para>
/// <para>
/// <b>Timing (Q305, answer 2).</b> Every keyframe arrives, wherever it sits; the
/// document runs to the later of Krita's range and its last keyframe, and
/// Krita's range becomes the playback range — absent when it is the whole
/// document, so a file that never narrowed it writes no key.
/// </para>
/// <para>
/// <b>Inherit Alpha (Q307): live where Lightbox can say it exactly, baked where
/// it cannot.</b> A layer with Krita's inherit alpha shows only where the layers
/// beneath it in its group have paint. A group whose inherit-alpha layers all
/// sit together at its top is exactly a folder with a shape (Q215), so it
/// becomes one and stays live. Anywhere else — a plain layer between two
/// inherit-alpha ones, the top level of the image — the clip is applied to the
/// drawings, and a drawing held while the layers beneath it change is split at
/// each change, because the clip changes with them.
/// </para>
/// <para>
/// <b>Cost.</b> Measured on the owner's Run-Idle (253 drawings at 2000×1000),
/// PNG encoding was three quarters of the import and drawing each tile set onto
/// a premultiplied canvas most of the rest. Tiles are now decoded straight to
/// premultiplied pixels, encoded with Skia's Sub filter at the default zlib
/// level — the same bytes on disk as the default, a third of the time on that
/// file — and every drawing in the file runs in one parallel list rather than a
/// layer at a time.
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

    /// <summary>How many refusals the dialog lists before saying how many more.</summary>
    private const int ListedRefusals = 40;

    /// <summary>The refusal dialog's title, summary and list for a file that will not open.</summary>
    /// <remarks>
    /// Capped (sensitivity-guardian, on review): a file of a hundred thousand
    /// unknown layers would otherwise put a hundred thousand lines in one dialog.
    /// The remedies are not one verb, unlike a PSD's "flatten", so the summary
    /// points at the step beside each (ui-critic).
    /// </remarks>
    public static (string Title, string Summary, string Detail) Refusal(string name, IReadOnlyList<KraUnsupported> reasons)
    {
        var listed = reasons.Take(ListedRefusals).Select(r => "• " + r).ToList();
        if (reasons.Count > ListedRefusals) listed.Add($"…and {reasons.Count - ListedRefusals} more.");
        return (
            "Cannot open this Krita file",
            $"“{name}” uses {reasons.Count} feature{(reasons.Count == 1 ? "" : "s")} Lightbox has no model for. "
                + "Applying the Krita step beside each one, then saving again, will let it open.",
            string.Join("\n\n", listed));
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

        var builder = new Builder(scene, kra, frameCount);
        builder.Add(kra.Layers, null, null);
        builder.Render();
        FolderTree.Settle(scene, null);

        if (scene.Layers.Count == 0)
            throw new FormatException("Krita: the file has no paint layers to open.");

        var notes = new List<string>(kra.Notes);
        if (builder.Live.Count > 0)
            notes.Add($"Inherit Alpha stays live on {Names(builder.Live)}, as a folder shape.");
        if (builder.Baked.Count > 0)
            notes.Add($"Inherit Alpha was applied to the drawings of {Names(builder.Baked)}.");
        if (builder.Cropped.Count > 0)
            notes.Add($"Paint outside the canvas was cropped on {Names(builder.Cropped)}.");

        return new KraImportResult(new Doc
        {
            Scene = scene,
            Palettes = [DocumentFactory.DefaultPalette()],
        }, notes);
    }

    private static string Names(IReadOnlyCollection<string> names)
    {
        var list = names.Distinct().ToList();
        return list.Count <= 3
            ? string.Join(", ", list.Select(n => $"\"{n}\""))
            : $"\"{list[0]}\", \"{list[1]}\" and {list.Count - 2} more layers";
    }

    /// <summary>A paint layer being built: its node, its layer, and where it sits.</summary>
    private sealed record Placed(KraNode Node, Layer Layer, IReadOnlyList<KraNode> Container, int Index, bool Shown);

    /// <summary>One drawing to make: a Krita drawing, clipped by bases when baked.</summary>
    private sealed record Job(KraDrawing Drawing, KraTransform? Transform, IReadOnlyList<(KraDrawing Drawing, KraTransform? Transform, double Opacity)> Bases);

    private sealed class Builder(Scene scene, KraImage kra, int frameCount)
    {
        private readonly List<Placed> _paint = [];
        private readonly List<(LayerGroup Folder, int Slot)> _empty = [];
        private readonly HashSet<KraNode> _baked = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<KraNode, Placed> _placed = new(ReferenceEqualityComparer.Instance);

        public List<string> Live { get; } = [];

        public List<string> Baked { get; } = [];

        public List<string> Cropped { get; } = [];

        /// <summary>Lay out folders and layers, bottom first, and decide each inherit-alpha layer's route.</summary>
        public void Add(IReadOnlyList<KraNode> nodes, LayerGroup? parent, KraNode? group)
        {
            for (var i = 0; i < nodes.Count; i++)
            {
                var node = nodes[i];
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
                    Add(node.Children, folder, node);
                    // A folder with nothing in it keeps its place by naming the
                    // layer above it (Q204), as an empty PSD folder does.
                    if (scene.Layers.Count == slot) _empty.Add((folder, slot));
                    continue;
                }

                var layer = new Layer
                {
                    Name = string.IsNullOrWhiteSpace(node.Name) ? "Layer" : node.Name,
                    Kind = LayerKind.Painted,
                    Visible = node.Visible,
                    Locked = node.Locked,
                    Opacity = node.Opacity,
                    BlendMode = KraBlendMap.For(node.CompositeOp),
                    GroupId = parent?.Id,
                    Cels = Enumerable.Range(0, frameCount).Select(_ => new Cel()).ToList(),
                };
                scene.Layers.Add(layer);
                var placed = new Placed(node, layer, nodes, i, node.Visible);
                _paint.Add(placed);
                _placed[node] = placed;
            }

            Decide(nodes, parent);

            if (parent is null)
            {
                foreach (var (folder, slot) in _empty)
                    folder.Under = slot < scene.Layers.Count ? scene.Layers[slot].Id : null;
            }
        }

        /// <summary>
        /// One container's inherit-alpha layers: a folder shape when they are
        /// one run at the top of a group with something beneath, baked otherwise.
        /// </summary>
        private void Decide(IReadOnlyList<KraNode> nodes, LayerGroup? folder)
        {
            var inherit = Enumerable.Range(0, nodes.Count)
                .Where(i => nodes[i].Kind == KraNodeKind.Paint && nodes[i].InheritAlpha).ToList();
            if (inherit.Count == 0) return;

            var first = inherit[0];
            var run = inherit.Count == nodes.Count - first; // every node from the first up is one
            var anchor = first > 0 ? TopPaint(nodes[first - 1]) : null;
            // A nested group beneath with inherit-alpha layers of its own would
            // count those raw in the folder's union; Krita counts them clipped.
            var cleanBeneath = nodes.Take(first).All(n => !HasInherit(n));
            if (folder is not null && run && anchor is not null && cleanBeneath)
            {
                folder.ShapeLayerId = _placed[anchor].Layer.Id;
                foreach (var i in inherit) Live.Add(nodes[i].Name);
                return;
            }
            foreach (var i in inherit)
            {
                _baked.Add(nodes[i]);
                Baked.Add(nodes[i].Name);
            }
        }

        /// <summary>The topmost paint layer in a node, at any depth, or null.</summary>
        private static KraNode? TopPaint(KraNode node)
        {
            if (node.Kind == KraNodeKind.Paint) return node;
            for (var i = node.Children.Count - 1; i >= 0; i--)
            {
                if (TopPaint(node.Children[i]) is { } found) return found;
            }
            return null;
        }

        private static bool HasInherit(KraNode node) =>
            node.Kind == KraNodeKind.Paint ? node.InheritAlpha : node.Children.Any(HasInherit);

        /// <summary>Every visible paint layer beneath index <paramref name="below"/> in a container, at any depth.</summary>
        private IEnumerable<KraNode> Beneath(IReadOnlyList<KraNode> nodes, int below)
        {
            for (var i = 0; i < below; i++)
            {
                foreach (var n in Shown(nodes[i])) yield return n;
            }
        }

        private static IEnumerable<KraNode> Shown(KraNode node)
        {
            if (!node.Visible) yield break;
            if (node.Kind == KraNodeKind.Paint)
            {
                // An inherit-alpha layer beneath adds nothing to the coverage:
                // it shows only inside what is already beneath it.
                if (!node.InheritAlpha) yield return node;
                yield break;
            }
            foreach (var child in node.Children)
            foreach (var n in Shown(child)) yield return n;
        }

        /// <summary>The drawing a layer shows on a frame: its last keyframe at or before it.</summary>
        private static KraDrawing? At(KraNode node, int frame)
        {
            KraDrawing? shown = null;
            foreach (var key in node.Keyframes)
            {
                if (key.Time > frame) break;
                shown = key.Drawing;
            }
            return shown;
        }

        /// <summary>Make every drawing in the file, in one parallel list, and put each in its cels.</summary>
        public void Render()
        {
            var jobs = new List<Job>();
            var index = new Dictionary<Job, int>(new JobComparer());
            var cels = new List<(Layer Layer, int Frame, int Job)>();
            var croppedBy = new List<string>();

            int JobOf(Job job)
            {
                if (!index.TryGetValue(job, out var at))
                {
                    at = jobs.Count;
                    jobs.Add(job);
                    index[job] = at;
                }
                return at;
            }

            foreach (var placed in _paint)
            {
                var node = placed.Node;
                if (!_baked.Contains(node))
                {
                    foreach (var key in node.Keyframes)
                        cels.Add((placed.Layer, key.Time, JobOf(new Job(key.Drawing, node.Transform, []))));
                    continue;
                }

                // Baked: a new drawing wherever this layer's drawing or any
                // drawing beneath it changes, and the same one again when a
                // combination comes back.
                var bases = Beneath(placed.Container, placed.Index).ToList();
                (KraDrawing? Own, KraDrawing?[] Under) last = (null, []);
                for (var frame = 0; frame < scene.FrameCount; frame++)
                {
                    var own = At(node, frame);
                    var under = bases.Select(b => At(b, frame)).ToArray();
                    if (frame > 0 && ReferenceEquals(own, last.Own) && under.SequenceEqual(last.Under, ReferenceEqualityComparer.Instance))
                        continue;
                    last = (own, under);
                    if (own is null) continue; // before this layer's first keyframe: nothing shows
                    var clip = bases.Select((b, i) => (Drawing: under[i], b.Transform, b.Opacity))
                        .Where(x => x.Drawing is not null)
                        .Select(x => (x.Drawing!, x.Transform, x.Opacity)).ToList();
                    cels.Add((placed.Layer, frame, JobOf(new Job(own, node.Transform, clip))));
                }
            }

            var frames = new Frame[jobs.Count];
            var lost = new bool[jobs.Count];
            try
            {
                Parallel.For(0, jobs.Count, new ParallelOptions { MaxDegreeOfParallelism = Workers },
                    i => frames[i] = Make(jobs[i], out lost[i]));
            }
            catch (AggregateException wrapped) when (wrapped.InnerExceptions.Count > 0)
            {
                // A damaged tile is a FormatException, as Open promises — not
                // "One or more errors occurred" (sensitivity-guardian, on review).
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(wrapped.InnerExceptions[0]).Throw();
                throw;
            }

            foreach (var (layer, frame, job) in cels)
            {
                layer.Cels[frame].Frame = frames[job];
                if (lost[job]) Cropped.Add(layer.Name);
            }
        }

        /// <summary>
        /// How many drawings are made at once: up to eight, and fewer as the
        /// canvas grows, so the canvases in flight stay under about 2 GB. A baked
        /// drawing holds three (the drawing, its clip, and a base being added).
        /// </summary>
        private int Workers
        {
            get
            {
                var perWorker = Math.Max(1L, (long)kra.Width * kra.Height * 12);
                var byMemory = (int)Math.Max(1, 2L * 1024 * 1024 * 1024 / perWorker);
                return Math.Clamp(Math.Min(Environment.ProcessorCount / 2, byMemory), 1, 8);
            }
        }

        /// <summary>One drawing, decoded, placed, clipped if baked, and encoded.</summary>
        private Frame Make(Job job, out bool lost)
        {
            lost = false;
            // A blank keyframe is a drawing with nothing on it — it ends the
            // hold before it — rather than a canvas of transparent pixels.
            if (job.Drawing.IsBlank) return new Frame();

            using var pixels = Pixels(job.Drawing, job.Transform, out lost);
            if (job.Bases.Count > 0) Clip(pixels, job.Bases);
            return new Frame { PngBase64 = Encode(pixels) };
        }

        /// <summary>A drawing on a canvas-sized premultiplied bitmap, transformed when its layer had a mask.</summary>
        private SKBitmap Pixels(KraDrawing drawing, KraTransform? transform, out bool lost)
        {
            var decoded = drawing.Decode(out lost, premultiplied: true);
            if (transform is not { } t) return decoded;

            using (decoded)
            {
                var placed = new SKBitmap(new SKImageInfo(kra.Width, kra.Height, SKColorType.Rgba8888, SKAlphaType.Premul));
                using var canvas = new SKCanvas(placed);
                canvas.Clear(SKColors.Transparent);
                canvas.SetMatrix(new SKMatrix((float)t.A, (float)t.B, (float)t.Tx, (float)t.C, (float)t.D, (float)t.Ty, 0, 0, 1));
                // FromPixels wraps the decoded bitmap rather than copying it.
                using var image = SKImage.FromPixels(decoded.PeekPixels());
                canvas.DrawImage(image, 0, 0, new SKSamplingOptions(SKCubicResampler.CatmullRom));
                return placed;
            }
        }

        /// <summary>
        /// Keep a drawing only where the layers beneath it have paint: its
        /// coverage times theirs, which is what Krita's inherit alpha shows.
        /// </summary>
        private void Clip(SKBitmap pixels, IReadOnlyList<(KraDrawing Drawing, KraTransform? Transform, double Opacity)> bases)
        {
            // How much of each pixel the bases leave uncovered, 0–1; the union
            // of layers at their opacities is one minus the product of that.
            var open = new float[kra.Width * kra.Height];
            Array.Fill(open, 1f);
            foreach (var (drawing, transform, opacity) in bases)
            {
                if (drawing.IsBlank) continue;
                using var basePixels = Pixels(drawing, transform, out _);
                var source = basePixels.GetPixelSpan();
                var o = (float)opacity / 255f;
                for (var i = 0; i < open.Length; i++)
                {
                    var a = source[i * 4 + 3];
                    if (a != 0) open[i] *= 1f - a * o;
                }
            }
            var target = pixels.GetPixelSpan();
            for (var i = 0; i < open.Length; i++)
            {
                var keep = 1f - open[i];
                if (keep >= 1f) continue;
                var p = i * 4;
                if (target[p + 3] == 0) continue;
                for (var c = 0; c < 4; c++) target[p + c] = (byte)(target[p + c] * keep + 0.5f);
            }
        }

        /// <summary>
        /// PNG with Skia's Sub filter at the default zlib level: the same size as
        /// the default encoder on the owner's drawings, in about a third of the time.
        /// </summary>
        private static string Encode(SKBitmap bitmap)
        {
            using var pixmap = bitmap.PeekPixels();
            using var data = pixmap.Encode(new SKPngEncoderOptions(SKPngEncoderFilterFlags.Sub, 6))
                ?? throw new InvalidOperationException("Skia could not encode a PNG.");
            return Convert.ToBase64String(data.AsSpan());
        }
    }

    /// <summary>Two jobs are one when they make the same drawing from the same parts.</summary>
    private sealed class JobComparer : IEqualityComparer<Job>
    {
        public bool Equals(Job? x, Job? y) =>
            x is not null && y is not null
            && ReferenceEquals(x.Drawing, y.Drawing)
            && Equals(x.Transform, y.Transform)
            && x.Bases.Count == y.Bases.Count
            && x.Bases.Zip(y.Bases).All(p => ReferenceEquals(p.First.Drawing, p.Second.Drawing)
                && Equals(p.First.Transform, p.Second.Transform) && p.First.Opacity == p.Second.Opacity);

        public int GetHashCode(Job job)
        {
            var hash = new HashCode();
            hash.Add(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(job.Drawing));
            foreach (var b in job.Bases) hash.Add(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(b.Drawing));
            return hash.ToHashCode();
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
