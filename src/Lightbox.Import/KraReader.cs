using System.Globalization;
using System.IO.Compression;
using System.Xml;
using System.Xml.Linq;

namespace Lightbox.Import;

/// <summary>
/// Reads a Krita <c>.kra</c>: the layer stack, the animation's timing, and a
/// way to decode each drawing when it is wanted.
/// </summary>
/// <remarks>
/// <para>
/// <b>What a .kra is.</b> A zip. <c>maindoc.xml</c> holds the canvas, the layer
/// tree (top first) and an <c>&lt;animation&gt;</c> block with the frame rate and
/// play range. A paint layer names a pixel file under
/// <c>&lt;image name&gt;/layers/</c>; an animated one also names a keyframes file
/// listing, per keyframe, its time, the pixel file holding its drawing and an
/// offset. Pixel files are <see cref="KraTiles"/>.
/// </para>
/// <para>
/// <b>Refuse by name, all at once</b>, the PSD reader's rule: a layer kind or
/// mask Lightbox has no model for changes what the picture looks like, so it is
/// not dropped, and every one found is listed with the Krita step that fixes it.
/// What does not change the picture — a selection mask, a hidden mask, the
/// reference-image layer — is left behind with a note instead.
/// </para>
/// <para>
/// <b>Hostile input.</b> Every length is bounded: the canvas, how much any entry
/// may inflate to, how many tiles a drawing may claim, how deep groups nest, and
/// how far along the timeline a keyframe may sit. XML is read with DTDs ignored
/// and no resolver, so nothing in a file can make the reader fetch anything, and
/// names from the file are only ever looked up in the archive — never used as a
/// path.
/// </para>
/// </remarks>
public static class KraReader
{
    private const int MaxSide = 30000;
    private const long MaxPixels = 512L * 1024 * 1024;
    private const int MaxEntries = 100_000;
    private const int MaxXml = 16 * 1024 * 1024;
    // Lightbox follows folders no deeper than FolderTree.MaxDepth; deeper is
    // refused here rather than cut there.
    private const int MaxDepth = 32;

    /// <summary>The furthest frame a keyframe may sit on.</summary>
    public const int MaxFrame = 100_000;

    // Whole-import budgets (sensitivity-guardian, on review). Each length above
    // is bounded on its own; these bound what the lengths add up to, the lesson
    // PsdReader's PixelBudget wrote down. A file of a few kilobytes could
    // otherwise declare tens of thousands of layers over a hundred thousand
    // frames, or a handful of canvas-sized drawings on a 23000-pixel canvas.

    /// <summary>Paint layers in one file.</summary>
    public const int MaxLayers = 4096;

    /// <summary>Layers × frames: every one is a cel in the document.</summary>
    public const long MaxCels = 2_000_000;

    /// <summary>
    /// Canvas pixels decoded across the whole import: one canvas per distinct
    /// drawing. About 1,900 drawings at 4K — a long animation — and no more.
    /// </summary>
    public const long MaxDecodedPixels = 16L * 1024 * 1024 * 1024;

    /// <summary>What one pixel file may inflate to, whatever its canvas.</summary>
    private const int MaxPixelFile = 1024 * 1024 * 1024;

    /// <summary>
    /// Krita's blend-mode ids whose meaning Lightbox has. Any other id is
    /// refused by name rather than drawn as Normal.
    /// </summary>
    public static readonly IReadOnlySet<string> BlendModes = new HashSet<string>(StringComparer.Ordinal)
    {
        "normal", "multiply", "screen", "overlay", "darken", "lighten", "dodge", "burn",
        "hard_light", "soft_light", "diff", "exclusion", "hue", "saturation", "color", "luminize",
    };

    private static readonly XNamespace Krita = "http://www.calligra.org/DTD/krita";
    private static readonly XNamespace Keys = "http://www.calligra.org/DTD/krita-keyframes";

    /// <summary>Read a .kra from its bytes.</summary>
    /// <exception cref="FormatException">The bytes are not a readable Krita file.</exception>
    /// <exception cref="KraUnsupportedException">It reads, and uses things Lightbox cannot represent.</exception>
    public static KraImage Read(byte[] bytes)
    {
        ZipArchive zip;
        try
        {
            zip = new ZipArchive(new MemoryStream(bytes, writable: false), ZipArchiveMode.Read);
        }
        catch (InvalidDataException ex)
        {
            throw new FormatException("Krita: the file is not a zip archive.", ex);
        }

        try
        {
            if (zip.Entries.Count > MaxEntries)
                throw new FormatException("Krita: the archive holds more entries than a drawing would.");
            var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);
            foreach (var entry in zip.Entries) entries.TryAdd(entry.FullName, entry);

            var main = entries.GetValueOrDefault("maindoc.xml")
                ?? throw new FormatException("Krita: there is no maindoc.xml.");
            var doc = Xml(Inflate(main, MaxXml));
            var image = doc.Root?.Element(Krita + "IMAGE")
                ?? throw new FormatException("Krita: maindoc.xml has no IMAGE.");

            var width = Int(image, "width");
            var height = Int(image, "height");
            if (width is < 1 or > MaxSide || height is < 1 or > MaxSide || (long)width * height > MaxPixels)
                throw new FormatException($"Krita: a canvas of {width}×{height} is larger than Lightbox will decode.");

            var name = (string?)image.Attribute("name") ?? "";
            Context? context = null;
            var reader = new KraImage(width, height, f => context!.ReadPixels(f), f => context!.ReadHead(f), zip) { Name = name };
            // How much one pixel file may inflate to: every tile it may claim,
            // stored as badly as a tile can be, and a line of header each.
            long perFile = (long)reader.MaxTilesPerDrawing * (64 * 64 * 4 * 2 + 64) + 4096;
            context = new Context(reader, entries, name + "/layers/", (int)Math.Min(MaxPixelFile, perFile));

            ReadAnimation(image, reader);
            reader.Layers = Stack(image.Element(Krita + "layers"), context, 0);

            if (image.Elements(Krita + "layers").Count() > 1)
                context.Notes.Add("Only the first layer stack in the file was read.");
            if (context.Refusals.Count > 0) throw new KraUnsupportedException(context.Refusals);
            Budget(reader);
            reader.Notes = context.Notes.Distinct().ToList();
            return reader;
        }
        catch
        {
            zip.Dispose();
            throw;
        }
    }

    /// <summary>Refuse a file whose parts are each reasonable and whose sum is not.</summary>
    private static void Budget(KraImage image)
    {
        var layers = image.PaintLayers().ToList();
        if (layers.Count > MaxLayers)
            throw new FormatException($"Krita: {layers.Count} paint layers is more than Lightbox will open from one file ({MaxLayers}).");
        var frames = (long)Math.Max(
            layers.SelectMany(l => l.Keyframes).Select(k => k.Time).DefaultIfEmpty(0).Max(),
            image.Range?.To ?? 0) + 1;
        if (layers.Count * frames > MaxCels)
            throw new FormatException(
                $"Krita: {layers.Count} layers over {frames} frames is more than Lightbox will open from one file.");
        var drawings = layers.Sum(l => (long)l.Keyframes.Select(k => k.Drawing).Distinct().Count());
        if (drawings * image.Width * image.Height > MaxDecodedPixels)
            throw new FormatException(
                $"Krita: {drawings} drawings at {image.Width}×{image.Height} is more than Lightbox will decode from one file.");
    }

    private static void ReadAnimation(XElement image, KraImage into)
    {
        if (image.Element(Krita + "animation") is not { } animation) return;
        if (animation.Element(Krita + "framerate") is { } rate
            && int.TryParse((string?)rate.Attribute("value"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var fps)
            && fps is >= 1 and <= 240)
        {
            into.Fps = fps;
        }
        if (animation.Element(Krita + "currentTime") is { } now
            && int.TryParse((string?)now.Attribute("value"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var time)
            && time is >= 0 and <= MaxFrame)
        {
            into.CurrentTime = time;
        }
        if (animation.Element(Krita + "range") is { } range)
        {
            var from = Int(range, "from");
            var to = Int(range, "to");
            if (from < 0 || to < from || to > MaxFrame)
                throw new FormatException($"Krita: a play range of {from}–{to} is not one Lightbox can hold.");
            into.Range = (from, to);
        }
    }

    /// <summary>A <c>&lt;layers&gt;</c> element's nodes, bottom first.</summary>
    private static List<KraNode> Stack(XElement? layers, Context context, int depth)
    {
        if (layers is null) return [];
        if (depth > MaxDepth) throw new FormatException("Krita: groups nest deeper than a drawing would.");
        var nodes = new List<KraNode>();
        // Krita lists the stack top first; Lightbox's is bottom first.
        foreach (var layer in layers.Elements(Krita + "layer").Reverse())
        {
            if (Node(layer, context, depth) is { } node) nodes.Add(node);
        }
        // The image's own masks sit in its top-level list, beside its layers
        // (a group's do too, and Group reads those). Only a global selection
        // is one in the owner's files; it is not part of the picture.
        if (depth == 0)
        {
            foreach (var mask in layers.Elements(Krita + "mask"))
            {
                if ((string?)mask.Attribute("nodetype") == "selectionmask")
                    context.Notes.Add("The global selection was left behind.");
                else
                    context.Refusals.Add(new KraUnsupported(MaskKind((string?)mask.Attribute("nodetype") ?? ""), null, "merge the mask into the layers it covers"));
            }
        }
        return nodes;
    }

    private static KraNode? Node(XElement layer, Context context, int depth)
    {
        var name = (string?)layer.Attribute("name") ?? "Layer";
        var type = (string?)layer.Attribute("nodetype") ?? "";
        // A name reaches refusals, notes and the status line; a file can make
        // it a megabyte long.
        if (name.Length > 128) name = name[..128] + "…";
        switch (type)
        {
            case "paintlayer":
                return Paint(layer, name, context);
            case "grouplayer":
                return Group(layer, name, context, depth);
            case "referenceimages":
                context.Notes.Add("Krita's reference images were left behind; they are not part of the picture.");
                return null;
            default:
                context.Refusals.Add(new KraUnsupported(LayerKind(type), name, LayerRemedy(type)));
                return null;
        }
    }

    private static KraNode Paint(XElement layer, string name, Context context)
    {
        var space = (string?)layer.Attribute("colorspacename") ?? "RGBA";
        if (space != "RGBA")
        {
            context.Refusals.Add(new KraUnsupported(
                $"{space} colour", name,
                "Image ▸ Convert Image Color Space… to RGB/Alpha, 8-bit integer"));
        }
        var (op, opacity) = Look(layer, name, context);
        var transform = Masks(layer, name, context);
        var file = (string?)layer.Attribute("filename")
            ?? throw new FormatException($"Krita: layer \"{name}\" names no pixel file.");
        var defaultPixel = context.DefaultPixel(file);

        List<KraKeyframe> keyframes;
        var keyFile = (string?)layer.Attribute("keyframes");
        var animated = !string.IsNullOrEmpty(keyFile);
        if (animated)
        {
            keyframes = Keyframes(keyFile!, name, defaultPixel, context);
        }
        else
        {
            // Not on the timeline: one drawing for the whole sequence, at the
            // layer's own offset.
            keyframes = [new KraKeyframe(0, context.Drawing(file, defaultPixel, Int(layer, "x", 0), Int(layer, "y", 0)))];
        }

        // Krita switches channels off per layer; with alpha off the layer
        // inherits the alpha beneath it. Colour channels switched off have no
        // equivalent here.
        var channels = (string?)layer.Attribute("channelflags") ?? "";
        var inherit = channels == "1110";
        if (channels is not ("" or "1111" or "1110"))
        {
            context.Refusals.Add(new KraUnsupported(
                "colour channels switched off", name, "turn every channel back on in the layer's properties"));
        }

        return new KraNode
        {
            Name = name,
            Kind = KraNodeKind.Paint,
            InheritAlpha = inherit,
            Visible = Flag(layer, "visible", true),
            Locked = Flag(layer, "locked", false),
            Opacity = opacity,
            CompositeOp = op,
            Keyframes = keyframes,
            Animated = animated,
            Transform = transform,
        };
    }

    private static KraNode Group(XElement layer, string name, Context context, int depth)
    {
        var (op, opacity) = Look(layer, name, context);
        // A Lightbox folder has no opacity or blend of its own: it is a way of
        // arranging layers, not a picture composited on its own.
        if (opacity < 1 || op != "normal")
        {
            context.Refusals.Add(new KraUnsupported(
                "a group with its own opacity or blend mode", name,
                "set the group to Normal at 100% and give its layers the look, or merge the group"));
        }
        if (layer.Element(Krita + "masks")?.Elements().Any() == true)
        {
            context.Refusals.Add(new KraUnsupported("a mask on a group", name, "move the mask onto a layer, or merge the group"));
        }
        if ((string?)layer.Attribute("keyframes") is { Length: > 0 })
        {
            context.Refusals.Add(new KraUnsupported("keyframes on a group", name, "key the layers inside it instead"));
        }
        if ((string?)layer.Attribute("channelflags") is { Length: > 0 } flags && flags != "1111")
        {
            context.Refusals.Add(new KraUnsupported(
                "Inherit Alpha or a channel switched off on a group", name, "turn it off on the group and on the layers inside it instead"));
        }

        var children = Stack(layer.Element(Krita + "layers"), context, depth + 1);

        // A group's masks are not in a <masks> element as a layer's are: Krita
        // writes them into the group's own <layers> list, beside its children
        // — five of the eight transform masks in the owner's files sit there,
        // and the first build of this reader walked past every one of them,
        // drawing two figures hundreds of pixels from where Krita drew them. A
        // static free transform on a group moves every drawing inside it, which
        // for a pass-through group at Normal is the same picture as moving the
        // group's composite (an isolated group that blends is refused below).
        var groupMasks = layer.Element(Krita + "layers")?.Elements(Krita + "mask") ?? [];
        if (Masks(groupMasks, name, context) is { } moved)
        {
            foreach (var child in children) Place(child, moved);
        }

        // A Krita group that is not pass-through composites its layers on their
        // own first, so a Multiply inside it multiplies only its siblings. A
        // Lightbox folder is always pass-through: the same layers would multiply
        // everything beneath the folder too. Normal layers come out the same
        // either way, which is why only a blend mode is refused (adversary, on
        // review).
        if (!Flag(layer, "passthrough", false) && children.Any(Blends))
        {
            context.Refusals.Add(new KraUnsupported(
                "a group that blends its layers among themselves (not Pass Through)", name,
                "turn on Pass Through for the group, or merge the group"));
        }

        return new KraNode
        {
            Name = name,
            Kind = KraNodeKind.Group,
            Visible = Flag(layer, "visible", true),
            Locked = Flag(layer, "locked", false),
            Collapsed = Flag(layer, "collapsed", false),
            Children = children,
        };
    }

    /// <summary>Whether a node, or anything inside it, uses a blend mode other than Normal.</summary>
    private static bool Blends(KraNode node) =>
        node.CompositeOp != "normal" || node.Children.Any(Blends);

    /// <summary>A node's blend id and opacity, refusing an id Lightbox cannot draw.</summary>
    private static (string Op, double Opacity) Look(XElement layer, string name, Context context)
    {
        var op = (string?)layer.Attribute("compositeop") ?? "normal";
        if (!BlendModes.Contains(op))
        {
            context.Refusals.Add(new KraUnsupported(
                $"the \"{(op.Length > 32 ? op[..32] : op)}\" blend mode", name,
                "choose a blend mode Lightbox has (Normal, Multiply, Screen, Overlay, …) or merge the layer down"));
            op = "normal";
        }
        var opacity = Math.Clamp(Int(layer, "opacity", 255), 0, 255) / 255.0;
        return (op, opacity);
    }

    /// <summary>
    /// A paint layer's masks: a static free transform is returned to be baked
    /// (Q305, answer 1), what does not change the picture is noted, and the rest
    /// is refused by name.
    /// </summary>
    /// <summary>Apply a group's transform to everything inside it, after each layer's own.</summary>
    private static void Place(KraNode node, KraTransform outer)
    {
        if (node.Kind == KraNodeKind.Group)
        {
            foreach (var child in node.Children) Place(child, outer);
            return;
        }
        node.Transform = node.Transform is { } inner ? Then(inner, outer) : outer;
    }

    /// <summary><paramref name="first"/>, then <paramref name="second"/>: the matrix product second·first.</summary>
    internal static KraTransform Then(KraTransform first, KraTransform second) => new(
        second.A * first.A + second.B * first.C,
        second.A * first.B + second.B * first.D,
        second.A * first.Tx + second.B * first.Ty + second.Tx,
        second.C * first.A + second.D * first.C,
        second.C * first.B + second.D * first.D,
        second.C * first.Tx + second.D * first.Ty + second.Ty);

    private static KraTransform? Masks(XElement layer, string name, Context context) =>
        Masks(layer.Element(Krita + "masks")?.Elements(Krita + "mask") ?? [], name, context);

    private static KraTransform? Masks(IEnumerable<XElement> masks, string name, Context context)
    {
        KraTransform? transform = null;
        foreach (var mask in masks)
        {
            var type = (string?)mask.Attribute("nodetype") ?? "";
            var visible = Flag(mask, "visible", true);
            if (type == "selectionmask")
            {
                context.Notes.Add("Local selections were left behind.");
                continue;
            }
            if (!visible)
            {
                context.Notes.Add($"A hidden mask on \"{name}\" was left behind.");
                continue;
            }
            if (type != "transformmask")
            {
                context.Refusals.Add(new KraUnsupported(MaskKind(type), name, "merge the mask into its layer, or delete it"));
                continue;
            }
            if ((string?)mask.Attribute("keyframes") is { Length: > 0 })
            {
                context.Refusals.Add(new KraUnsupported("an animated transform mask", name, "merge the mask into its layer"));
                continue;
            }
            if (transform is not null)
            {
                context.Refusals.Add(new KraUnsupported("a second transform mask", name, "merge one of them down"));
                continue;
            }
            transform = FreeTransform(mask, name, context);
            if (transform is not null)
                context.Notes.Add($"The transform mask on \"{name}\" was applied to its drawings.");
        }
        return transform;
    }

    /// <summary>
    /// The matrix of a free transform mask, as Krita composes it: centre the
    /// original on the origin, scale, shear, turn, and put it at the
    /// transformed centre. Perspective and the other transform modes are
    /// refused — they are not affine, and a Lightbox drawing has no warp.
    /// </summary>
    private static KraTransform? FreeTransform(XElement mask, string name, Context context)
    {
        var file = (string?)mask.Attribute("filename") ?? "";
        var config = context.Optional(file + ".transformconfig", 1024 * 1024);
        if (config is null)
        {
            context.Refusals.Add(new KraUnsupported("a transform mask with no settings", name, "merge the mask into its layer"));
            return null;
        }
        var data = Xml(config).Root?.Element("data");
        var free = data?.Element("free_transform");
        if (free is null || ((string?)data!.Attribute("mode") ?? "0") != "0")
        {
            context.Refusals.Add(new KraUnsupported(
                "a warp, cage, liquify, mesh or perspective transform mask", name,
                "merge the mask into its layer"));
            return null;
        }

        double Value(string key) => Number(free.Element(key)?.Attribute("value"), 0);
        (double X, double Y) Point(string key) =>
            (Number(free.Element(key)?.Attribute("x"), 0), Number(free.Element(key)?.Attribute("y"), 0));

        var flat = free.Element("flattenedPerspectiveTransform");
        var perspective = flat is not null
            && (Number(flat.Attribute("m13"), 0) != 0 || Number(flat.Attribute("m23"), 0) != 0
                || Number(flat.Attribute("m33"), 1) != 1);
        if (Value("aX") != 0 || Value("aY") != 0 || perspective)
        {
            context.Refusals.Add(new KraUnsupported("a perspective transform mask", name, "merge the mask into its layer"));
            return null;
        }

        var (ox, oy) = Point("originalCenter");
        var (cx, cy) = Point("transformedCenter");
        var sx = Value("scaleX");
        var sy = Value("scaleY");
        var hx = Value("shearX");
        var hy = Value("shearY");
        var turn = Value("aZ");
        double[] all = [ox, oy, cx, cy, sx, sy, hx, hy, turn];
        if (all.Any(v => !double.IsFinite(v) || Math.Abs(v) > 1e7) || Math.Abs(sx) < 1e-4 || Math.Abs(sy) < 1e-4)
        {
            context.Refusals.Add(new KraUnsupported("a transform mask that flattens or overflows the layer", name, "merge the mask into its layer"));
            return null;
        }

        // Shear as Krita applies it — x by y first, then y by the sheared x —
        // then scale beneath it and the turn above.
        double s00 = 1, s01 = hx, s10 = hy, s11 = hy * hx + 1;
        double m00 = s00 * sx, m01 = s01 * sy, m10 = s10 * sx, m11 = s11 * sy;
        var (cos, sin) = (Math.Cos(turn), Math.Sin(turn));
        double a = cos * m00 - sin * m10, b = cos * m01 - sin * m11;
        double c = sin * m00 + cos * m10, d = sin * m01 + cos * m11;
        return new KraTransform(a, b, cx - (a * ox + b * oy), c, d, cy - (c * ox + d * oy));
    }

    private static List<KraKeyframe> Keyframes(string file, string layerName, byte[]? defaultPixel, Context context)
    {
        var bytes = context.Optional(file, MaxXml)
            ?? throw new FormatException($"Krita: layer \"{layerName}\" names a keyframes file that is not in the archive.");
        var root = Xml(bytes).Root ?? throw new FormatException("Krita: an empty keyframes file.");
        var keyframes = new List<KraKeyframe>();
        foreach (var channel in root.Elements(Keys + "channel"))
        {
            var channelName = (string?)channel.Attribute("name") ?? "";
            if (channelName != "content")
            {
                context.Refusals.Add(new KraUnsupported(
                    $"animated {Channel(channelName)}", layerName,
                    "this build reads drawings, not property keys; remove the keys or bake them into the drawings"));
                continue;
            }
            foreach (var key in channel.Elements(Keys + "keyframe"))
            {
                var time = Int(key, "time");
                if (time < 0 || time > MaxFrame)
                    throw new FormatException($"Krita: a keyframe on \"{layerName}\" sits at frame {time}.");
                var pixels = (string?)key.Attribute("frame")
                    ?? throw new FormatException($"Krita: a keyframe on \"{layerName}\" names no drawing.");
                var offset = key.Element(Keys + "offset");
                var dx = offset is null ? 0 : Int(offset, "x", 0);
                var dy = offset is null ? 0 : Int(offset, "y", 0);
                keyframes.Add(new KraKeyframe(time, context.Drawing(pixels, defaultPixel, dx, dy)));
            }
        }
        keyframes.Sort((x, y) => x.Time.CompareTo(y.Time));
        for (var i = 1; i < keyframes.Count; i++)
        {
            if (keyframes[i].Time == keyframes[i - 1].Time)
                throw new FormatException($"Krita: two keyframes on \"{layerName}\" share frame {keyframes[i].Time}.");
        }
        return keyframes;
    }

    private static string Channel(string id) => id switch
    {
        "opacity" => "opacity",
        "transform" or "transform_pos_x" or "transform_pos_y" or "transform_rotation_z"
            or "transform_scale_x" or "transform_scale_y" => "position, rotation or scale",
        _ => $"\"{(id.Length > 32 ? id[..32] : id)}\"",
    };

    private static string LayerKind(string type) => type switch
    {
        "adjustmentlayer" => "a filter layer",
        "generatorlayer" => "a fill layer",
        "shapelayer" => "a vector layer",
        "clonelayer" => "a clone layer",
        "filelayer" => "a file layer",
        _ => $"a \"{(type.Length > 32 ? type[..32] : type)}\" layer",
    };

    private static string LayerRemedy(string type) => type switch
    {
        "shapelayer" or "filelayer" or "clonelayer" or "generatorlayer" =>
            "convert it to a paint layer",
        _ => "merge it into the layer beneath",
    };

    private static string MaskKind(string type) => type switch
    {
        "transparencymask" => "a transparency mask",
        "filtermask" => "a filter mask",
        "colorizemask" => "a colorize mask",
        _ => $"a \"{(type.Length > 32 ? type[..32] : type)}\" mask",
    };

    private static XDocument Xml(byte[] bytes)
    {
        var settings = new XmlReaderSettings
        {
            // Krita writes a DOCTYPE; it is skipped, never fetched or expanded.
            DtdProcessing = DtdProcessing.Ignore,
            XmlResolver = null,
            MaxCharactersInDocument = MaxXml,
            IgnoreComments = true,
        };
        try
        {
            using var reader = XmlReader.Create(new MemoryStream(bytes, writable: false), settings);
            return XDocument.Load(reader);
        }
        catch (XmlException ex)
        {
            throw new FormatException("Krita: an XML part of the file is malformed.", ex);
        }
    }

    private static byte[] Inflate(ZipArchiveEntry entry, int limit)
    {
        if (entry.Length > limit) throw new FormatException($"Krita: {entry.Name} is larger than a drawing's would be.");
        try
        {
            using var source = entry.Open();
            using var into = new MemoryStream();
            var buffer = new byte[81920];
            int read;
            while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
            {
                if (into.Length + read > limit)
                    throw new FormatException($"Krita: {entry.Name} unpacks to more than a drawing could need.");
                into.Write(buffer, 0, read);
            }
            return into.ToArray();
        }
        catch (InvalidDataException ex)
        {
            throw new FormatException($"Krita: {entry.Name} is damaged.", ex);
        }
    }

    private static int Int(XElement element, string attribute) =>
        int.TryParse((string?)element.Attribute(attribute), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value)
            ? value
            : throw new FormatException($"Krita: {element.Name.LocalName} has no whole-number {attribute}.");

    private static int Int(XElement element, string attribute, int fallback) =>
        element.Attribute(attribute) is null ? fallback : Int(element, attribute);

    private static double Number(XAttribute? attribute, double fallback) =>
        attribute is null ? fallback
        : double.TryParse(attribute.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value
        : throw new FormatException($"Krita: \"{attribute.Value}\" is not a number.");

    private static bool Flag(XElement element, string attribute, bool fallback) =>
        (string?)element.Attribute(attribute) switch
        {
            null => fallback,
            "1" or "true" => true,
            _ => false,
        };

    /// <summary>What reading one file accumulates.</summary>
    private sealed class Context(KraImage image, Dictionary<string, ZipArchiveEntry> entries, string folder, int fileLimit)
    {
        private readonly Dictionary<(string, int, int), KraDrawing> _drawings = [];

        public List<KraUnsupported> Refusals { get; } = [];

        public List<string> Notes { get; } = [];

        /// <summary>One drawing per file and offset, so a cloned frame is one drawing.</summary>
        public KraDrawing Drawing(string file, byte[]? defaultPixel, int dx, int dy)
        {
            if (!entries.ContainsKey(folder + file))
                throw new FormatException($"Krita: the drawing \"{(file.Length > 64 ? file[..64] : file)}\" is not in the archive.");
            var key = (file, dx, dy);
            if (!_drawings.TryGetValue(key, out var drawing))
                _drawings[key] = drawing = new KraDrawing(image, file, defaultPixel, dx, dy);
            return drawing;
        }

        /// <summary>
        /// One reader of the archive at a time: a <see cref="ZipArchive"/> shares
        /// one stream, and the importer decodes drawings in parallel. Only the
        /// inflate is held here; the decoding that follows is not.
        /// </summary>
        private readonly Lock _archive = new();

        public byte[] ReadPixels(string file)
        {
            var entry = entries.GetValueOrDefault(folder + file)
                ?? throw new FormatException("Krita: a drawing is not in the archive.");
            lock (_archive) return Inflate(entry, fileLimit);
        }

        /// <summary>The first few hundred bytes of a pixel file: enough for its header.</summary>
        public byte[] ReadHead(string file)
        {
            var entry = entries.GetValueOrDefault(folder + file)
                ?? throw new FormatException("Krita: a drawing is not in the archive.");
            try
            {
                using var held = _archive.EnterScope();
                using var source = entry.Open();
                var head = new byte[256];
                var read = 0;
                int n;
                while (read < head.Length && (n = source.Read(head, read, head.Length - read)) > 0) read += n;
                return head[..read];
            }
            catch (InvalidDataException ex)
            {
                throw new FormatException($"Krita: {entry.Name} is damaged.", ex);
            }
        }

        /// <summary>The layer's default pixel (BGRA), or null for transparent.</summary>
        public byte[]? DefaultPixel(string file)
        {
            var bytes = Optional(file + ".defaultpixel", 64);
            if (bytes is null) return null;
            if (bytes.Length != 4) throw new FormatException("Krita: a default pixel is not four bytes.");
            return bytes;
        }

        public byte[]? Optional(string file, int limit) =>
            entries.GetValueOrDefault(folder + file) is { } entry ? Inflate(entry, limit) : null;
    }
}
