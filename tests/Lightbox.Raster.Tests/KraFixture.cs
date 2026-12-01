using System.Globalization;
using System.IO.Compression;
using System.Security;
using System.Text;

namespace Lightbox.Raster.Tests;

/// <summary>
/// Writes small <c>.kra</c> files the way Krita 5 does, for tests: a zip of
/// <c>maindoc.xml</c>, per-layer keyframes files, and tiled pixel files with
/// LZF-packed planar BGRA tiles.
/// </summary>
/// <remarks>
/// The layout was read off the owner's own files (Krita 5.2.2) rather than a
/// specification, and the reader's local test against one of them
/// (<c>LIGHTBOX_KRA_SAMPLE</c>) is what keeps this writer honest: a fixture that
/// drifted from what Krita writes would pass here and fail there. The owner's
/// files stay out of the repository (Q306).
/// </remarks>
public sealed class KraFixture
{
    public int Width { get; set; } = 128;

    public int Height { get; set; } = 128;

    public string Name { get; set; } = "Fixture";

    public int Fps { get; set; } = 24;

    /// <summary>Krita's play range, or null for a file with no animation block.</summary>
    public (int From, int To)? Range { get; set; } = (0, 11);

    /// <summary>Top-level layers, top first — as Krita lists them.</summary>
    public List<KraLayerFixture> Layers { get; } = [];

    /// <summary>Entries added verbatim (for hostile files), by full name.</summary>
    public Dictionary<string, byte[]> Extra { get; } = [];

    /// <summary>Replaces the generated maindoc.xml when set.</summary>
    public string? MainDoc { get; set; }

    private int _next = 2;

    public byte[] Build()
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            Put(zip, "mimetype", Encoding.ASCII.GetBytes("application/x-krita"));
            var layers = new StringBuilder();
            foreach (var layer in Layers) Write(zip, layer, layers, 3);
            var animation = Range is { } range
                ? $"""
                     <animation>
                      <framerate type="value" value="{Fps}"/>
                      <range type="timerange" from="{range.From}" to="{range.To}"/>
                      <currentTime type="value" value="0"/>
                     </animation>
                    """
                : "";
            var main = MainDoc ?? $"""
                <?xml version="1.0" encoding="UTF-8"?>
                <!DOCTYPE DOC PUBLIC '-//KDE//DTD krita 2.0//EN' 'http://www.calligra.org/DTD/krita-2.0.dtd'>
                <DOC xmlns="http://www.calligra.org/DTD/krita" syntaxVersion="2.0" editor="Krita" kritaVersion="5.2.2">
                 <IMAGE name="{Esc(Name)}" width="{Width}" height="{Height}" colorspacename="RGBA" mime="application/x-kra" x-res="72" y-res="72" profile="sRGB-elle-V2-srgbtrc.icc" description="">
                  <layers>
                {layers}  </layers>
                {animation}
                 </IMAGE>
                </DOC>
                """;
            Put(zip, "maindoc.xml", Encoding.UTF8.GetBytes(main));
            foreach (var (name, bytes) in Extra) Put(zip, name, bytes);
        }
        return buffer.ToArray();
    }

    private void Write(ZipArchive zip, KraLayerFixture layer, StringBuilder into, int indent)
    {
        var pad = new string(' ', indent);
        var file = $"layer{_next++}";
        var attrs = $"name=\"{Esc(layer.Name)}\" nodetype=\"{layer.NodeType}\" filename=\"{file}\" "
            + $"visible=\"{(layer.Visible ? 1 : 0)}\" locked=\"{(layer.Locked ? 1 : 0)}\" collapsed=\"{(layer.Collapsed ? 1 : 0)}\" "
            + $"opacity=\"{layer.Opacity}\" compositeop=\"{layer.CompositeOp}\" x=\"{layer.X}\" y=\"{layer.Y}\" "
            + "intimeline=\"1\" colorlabel=\"0\" uuid=\"{00000000-0000-0000-0000-000000000000}\"";
        if (layer.NodeType == "paintlayer") attrs += $" colorspacename=\"{layer.ColorSpace}\" onionskin=\"0\" channellockflags=\"1111\" channelflags=\"{layer.ChannelFlags}\"";
        if (layer.NodeType == "grouplayer") attrs += $" passthrough=\"{(layer.PassThrough ? 1 : 0)}\"";

        var folder = Name + "/layers/";
        if (layer.NodeType == "paintlayer")
        {
            Put(zip, folder + file + ".defaultpixel", layer.DefaultPixel);
            if (layer.Keyframes.Count == 0)
            {
                Put(zip, folder + file, Tiles(layer.Still));
            }
            else
            {
                attrs += $" keyframes=\"{file}.keyframes.xml\"";
                var keys = new StringBuilder();
                var written = new Dictionary<KraDrawingFixture, string>(ReferenceEqualityComparer.Instance);
                var n = 0;
                foreach (var key in layer.Keyframes)
                {
                    if (!written.TryGetValue(key.Drawing, out var pixels))
                    {
                        pixels = n++ == 0 ? file : $"{file}.f{n}";
                        written[key.Drawing] = pixels;
                        Put(zip, folder + pixels, Tiles(key.Drawing));
                        Put(zip, folder + pixels + ".defaultpixel", layer.DefaultPixel);
                    }
                    keys.Append($"""
                          <keyframe time="{key.Time}" color-label="0" frame="{pixels}">
                           <offset type="point" x="{key.X}" y="{key.Y}"/>
                          </keyframe>

                        """);
                }
                var channels = $" <channel name=\"content\">\n{keys} </channel>\n" + layer.ExtraChannels;
                Put(zip, folder + file + ".keyframes.xml", Encoding.UTF8.GetBytes($"""
                    <?xml version="1.0" encoding="UTF-8"?>
                    <!DOCTYPE keyframes PUBLIC '-//KDE//DTD krita-keyframes 1.0//EN' 'http://www.calligra.org/DTD/krita-keyframes-1.0.dtd'>
                    <keyframes xmlns="http://www.calligra.org/DTD/krita-keyframes">
                    {channels}</keyframes>
                    """));
            }
        }

        var children = new StringBuilder();
        foreach (var child in layer.Children) Write(zip, child, children, indent + 2);
        var masks = new StringBuilder();
        foreach (var mask in layer.Masks)
        {
            var maskFile = $"mask{_next++}";
            masks.Append($"{pad}  <mask nodetype=\"{mask.NodeType}\" name=\"{Esc(mask.Name)}\" filename=\"{maskFile}\" visible=\"{(mask.Visible ? 1 : 0)}\" x=\"0\" y=\"0\"{(mask.Animated ? $" keyframes=\"{maskFile}.keyframes.xml\"" : "")}/>\n");
            if (mask.Config is { } config) Put(zip, folder + maskFile + ".transformconfig", Encoding.UTF8.GetBytes(config));
        }

        // Where Krita 5 writes masks, read off the owner's files: a paint
        // layer's in a <masks> element, a group's in its own <layers> list
        // beside its children.
        var inner = layer.NodeType == "grouplayer"
            ? $"{pad} <layers>\n{masks}{children}{pad} </layers>\n"
            : masks.Length > 0 ? $"{pad} <masks>\n{masks}{pad} </masks>\n" : "";
        into.Append(inner.Length == 0 ? $"{pad}<layer {attrs}/>\n" : $"{pad}<layer {attrs}>\n{inner}{pad}</layer>\n");
    }

    /// <summary>A pixel file: the five header lines, then each tile packed.</summary>
    public static byte[] Tiles(KraDrawingFixture? drawing)
    {
        var tiles = drawing?.Tiles ?? [];
        using var into = new MemoryStream();
        void Line(string text) => into.Write(Encoding.ASCII.GetBytes(text + "\n"));
        Line("VERSION 2");
        Line("TILEWIDTH 64");
        Line("TILEHEIGHT 64");
        Line("PIXELSIZE 4");
        Line($"DATA {tiles.Count}");
        foreach (var tile in tiles)
        {
            var planar = new byte[64 * 64 * 4];
            for (var y = 0; y < 64; y++)
            for (var x = 0; x < 64; x++)
            {
                var (r, g, b, a) = tile.Pixel(x, y);
                var i = y * 64 + x;
                planar[i] = b;
                planar[4096 + i] = g;
                planar[8192 + i] = r;
                planar[12288 + i] = a;
            }
            var packed = Pack(planar);
            Line($"{tile.X},{tile.Y},LZF,{packed.Length + 1}");
            into.WriteByte(1);
            into.Write(packed);
        }
        return into.ToArray();
    }

    /// <summary>
    /// LZF with literals and distance-one back-references — enough to pack the
    /// flat planes a test draws, and it exercises overlapping copies.
    /// </summary>
    public static byte[] Pack(byte[] input)
    {
        var output = new List<byte>();
        var literal = new List<byte>();
        void Flush()
        {
            for (var at = 0; at < literal.Count; at += 32)
            {
                var n = Math.Min(32, literal.Count - at);
                output.Add((byte)(n - 1));
                output.AddRange(literal.GetRange(at, n));
            }
            literal.Clear();
        }

        var i = 0;
        while (i < input.Length)
        {
            var run = 0;
            if (i > 0)
                while (i + run < input.Length && run < 264 && input[i + run] == input[i - 1]) run++;
            if (run >= 3)
            {
                Flush();
                var len = run - 2;
                if (len < 7)
                {
                    output.Add((byte)(len << 5));
                }
                else
                {
                    output.Add(7 << 5);
                    output.Add((byte)(len - 7));
                }
                output.Add(0);
                i += run;
            }
            else
            {
                literal.Add(input[i++]);
            }
        }
        Flush();
        return [.. output];
    }

    private static void Put(ZipArchive zip, string name, byte[] bytes)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Fastest);
        using var stream = entry.Open();
        stream.Write(bytes);
    }

    private static string Esc(string text) => SecurityElement.Escape(text) ?? "";
}

/// <summary>A layer in a <see cref="KraFixture"/>.</summary>
public sealed class KraLayerFixture
{
    public string Name { get; set; } = "Paint Layer";

    public string NodeType { get; set; } = "paintlayer";

    public string ColorSpace { get; set; } = "RGBA";

    public bool Visible { get; set; } = true;

    public bool Locked { get; set; }

    public bool Collapsed { get; set; }

    /// <summary>Krita's per-channel switches: empty when all are on, <c>1110</c> for Inherit Alpha.</summary>
    public string ChannelFlags { get; set; } = "";

    /// <summary>Inherit Alpha, as Krita writes it.</summary>
    public bool InheritAlpha { get => ChannelFlags == "1110"; set => ChannelFlags = value ? "1110" : ""; }

    /// <summary>A group's Pass Through; Krita's default for a new group is off.</summary>
    public bool PassThrough { get; set; }

    public int Opacity { get; set; } = 255;

    public string CompositeOp { get; set; } = "normal";

    /// <summary>The layer's own offset — what Krita writes for the current frame.</summary>
    public int X { get; set; }

    /// <inheritdoc cref="X"/>
    public int Y { get; set; }

    /// <summary>BGRA, as Krita stores it.</summary>
    public byte[] DefaultPixel { get; set; } = [0, 0, 0, 0];

    /// <summary>The drawing of a layer that is not on the timeline.</summary>
    public KraDrawingFixture? Still { get; set; }

    /// <summary>Content keyframes; a drawing used twice is written once (a clone).</summary>
    public List<KraKeyFixture> Keyframes { get; } = [];

    /// <summary>Further channels, verbatim, after the content channel.</summary>
    public string ExtraChannels { get; set; } = "";

    public List<KraLayerFixture> Children { get; } = [];

    public List<KraMaskFixture> Masks { get; } = [];

    /// <summary>A paint layer whose one drawing is a solid tile at (x, y).</summary>
    public static KraLayerFixture Solid(string name, byte r, byte g, byte b, byte a = 255, int x = 0, int y = 0) =>
        new() { Name = name, Still = KraDrawingFixture.Solid(r, g, b, a, x, y) };
}

/// <summary>A keyframe: a drawing from <see cref="Time"/>, moved by an offset.</summary>
public sealed record KraKeyFixture(int Time, KraDrawingFixture Drawing, int X = 0, int Y = 0);

/// <summary>One drawing: its tiles.</summary>
public sealed class KraDrawingFixture
{
    public List<KraTileFixture> Tiles { get; } = [];

    public static KraDrawingFixture Solid(byte r, byte g, byte b, byte a = 255, int x = 0, int y = 0)
    {
        var drawing = new KraDrawingFixture();
        drawing.Tiles.Add(new KraTileFixture(x, y, (_, _) => (r, g, b, a)));
        return drawing;
    }

    public static KraDrawingFixture Blank() => new();
}

/// <summary>A 64×64 tile at a position, with a pixel function (straight RGBA).</summary>
public sealed record KraTileFixture(int X, int Y, Func<int, int, (byte R, byte G, byte B, byte A)> Pixel);

/// <summary>A mask on a layer, with its transform settings when it has any.</summary>
public sealed record KraMaskFixture(string NodeType, string Name = "Mask", bool Visible = true, string? Config = null, bool Animated = false)
{
    /// <summary>A free transform mask that moves the layer by (dx, dy) and scales it about a centre.</summary>
    public static KraMaskFixture Move(double dx, double dy, double cx = 32, double cy = 32, double scale = 1, double turn = 0) =>
        new("transformmask", "Transform Mask", true, string.Create(CultureInfo.InvariantCulture, $"""
            <!DOCTYPE transform_params>
            <transform_params>
             <main id="tooltransformparams"/>
             <data mode="0">
              <free_transform>
               <transformedCenter type="pointf" x="{cx + dx}" y="{cy + dy}"/>
               <originalCenter type="pointf" x="{cx}" y="{cy}"/>
               <rotationCenterOffset type="pointf" x="0" y="0"/>
               <transformAroundRotationCenter type="value" value="0"/>
               <aX type="value" value="0"/>
               <aY type="value" value="0"/>
               <aZ type="value" value="{turn}"/>
               <cameraPos type="vector3d" x="0" y="0" z="1024"/>
               <scaleX type="value" value="{scale}"/>
               <scaleY type="value" value="{scale}"/>
               <shearX type="value" value="0"/>
               <shearY type="value" value="0"/>
               <keepAspectRatio type="value" value="0"/>
               <flattenedPerspectiveTransform type="transform" m11="1" m12="0" m13="0" m21="0" m22="1" m23="0" m31="0" m32="0" m33="1"/>
               <filterId type="value" value="Bicubic"/>
              </free_transform>
             </data>
            </transform_params>
            """));
}
