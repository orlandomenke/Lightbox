using System.Text.Json;
using SkiaSharp;

namespace Lightbox.App.Tests;

/// <summary>
/// A picture per real sheet, so a person can judge the slicing rather than
/// trust a count. Drawn from what Unity holds after its import (its rects and
/// pivots, read back by Inspect.cs), never from Lightbox's own record, so a
/// slicing Lightbox misread would show here as a mismatch.
/// </summary>
internal static class UnitySliceReport
{
    /// <summary>Where the pictures go: LIGHTBOX_UNITY_E2E_REPORT, or beside the fixture project.</summary>
    public static string Folder(string project) =>
        Environment.GetEnvironmentVariable("LIGHTBOX_UNITY_E2E_REPORT") is { Length: > 0 } set
            ? set
            : Path.Combine(Path.GetDirectoryName(project)!, "report");

    private static readonly SKColor[] Palette =
    [
        new(0, 200, 255), new(255, 200, 0), new(0, 230, 120), new(255, 90, 90), new(180, 120, 255), new(255, 150, 40),
    ];

    private static readonly SKColor Edited = new(255, 0, 255);

    /// <param name="sprites">Unity's sprites in clip order: name, rect (x, y up, w, h) and pivot (0..1, y up).</param>
    /// <param name="after">The sheet after the write; null while only the slicing is being shown.</param>
    public static void Write(string path, string title, SKBitmap before, SKBitmap? after,
        IReadOnlyList<(string Name, double[] Rect, double[] Pivot)> sprites, string? edited)
    {
        const int Pad = 12, Head = 30, MaxSheet = 900, StripHeight = 120, MaxRow = 1800;
        // Small pixel-art sheets are enlarged by whole pixels so the cell edges can be judged.
        var scale = Math.Min(4.0, (double)MaxSheet / Math.Max(before.Width, before.Height));
        if (scale >= 1) scale = Math.Floor(scale);
        var (sw, sh) = ((int)(before.Width * scale), (int)(before.Height * scale));
        var panels = after is null ? 1 : 2;

        // The filmstrip: each sprite at a common scale, its pivot on one baseline.
        // Scaled to the typical sprite, not the tallest: one bad rect the size
        // of half the sheet would otherwise shrink every real sprite to a dot.
        var typical = sprites.Select(s => s.Rect[3]).Order().ElementAt(sprites.Count / 2);
        var stripScale = Math.Min(4.0, StripHeight / typical);
        var tallest = sprites.Max(s => s.Rect[3]);
        if (tallest * stripScale > 3 * StripHeight) stripScale = 3.0 * StripHeight / tallest;
        var above = sprites.Max(s => s.Rect[3] * (1 - s.Pivot[1])) * stripScale;
        var below = sprites.Max(s => s.Rect[3] * s.Pivot[1]) * stripScale;
        var slot = (int)Math.Ceiling(sprites.Max(s => s.Rect[2]) * stripScale) + 8;
        var perRow = Math.Max(1, (MaxRow - 2 * Pad) / slot);
        var stripRows = (sprites.Count + perRow - 1) / perRow;
        var rowHeight = (int)Math.Ceiling(above + below) + 22;

        var width = Math.Max(Pad + panels * (sw + Pad), Pad * 2 + Math.Min(sprites.Count, perRow) * slot);
        var height = Head + sh + Pad + 24 + stripRows * rowHeight + Pad;
        using var bmp = new SKBitmap(width, height);
        using var canvas = new SKCanvas(bmp);
        canvas.Clear(new SKColor(40, 40, 44));
        using var font = new SKFont(SKTypeface.Default, 14);
        using var small = new SKFont(SKTypeface.Default, 11);
        using var text = new SKPaint { Color = SKColors.White, IsAntialias = true };
        canvas.DrawText(title, Pad, 20, SKTextAlign.Left, font, text);

        for (var p = 0; p < panels; p++)
        {
            var sheet = p == 0 ? before : after!;
            var left = Pad + p * (sw + Pad);
            var dest = SKRect.Create(left, Head, sw, sh);
            Checker(canvas, dest);
            using (var image = SKImage.FromBitmap(sheet))
                canvas.DrawImage(image, dest, scale >= 1 ? new SKSamplingOptions(SKFilterMode.Nearest) : new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
            canvas.DrawText(p == 0 ? "before: Unity's slicing" : "after the write", left, Head + sh + 16, SKTextAlign.Left, small, text);
            for (var i = 0; i < sprites.Count; i++)
            {
                var (name, r, pv) = sprites[i];
                var top = sheet.Height - r[1] - r[3];   // Unity counts rows up
                var box = SKRect.Create((float)(left + r[0] * scale), (float)(Head + top * scale), (float)(r[2] * scale), (float)(r[3] * scale));
                var colour = name == edited ? Edited : Palette[i % Palette.Length];
                using var stroke = new SKPaint { Color = colour, Style = SKPaintStyle.Stroke, StrokeWidth = name == edited ? 3 : 1.5f };
                canvas.DrawRect(box, stroke);
                var (px, py) = (box.Left + (float)(pv[0] * box.Width), box.Bottom - (float)(pv[1] * box.Height));
                canvas.DrawLine(px - 5, py, px + 5, py, stroke);
                canvas.DrawLine(px, py - 5, px, py + 5, stroke);
                Label(canvas, (i + 1).ToString(), box.Left + 2, box.Top + 12, small, colour);
            }
        }

        // ---- filmstrip in clip order ----------------------------------------------
        var stripTop = Head + sh + Pad + 24;
        canvas.DrawText("clip order, aligned on each sprite's pivot (red line):", Pad, stripTop - 6, SKTextAlign.Left, small, text);
        using var baseline = new SKPaint { Color = new SKColor(255, 60, 60), StrokeWidth = 1 };
        for (var row = 0; row < stripRows; row++)
        {
            var y0 = stripTop + row * rowHeight;
            var pivotY = (float)(y0 + above);
            canvas.DrawLine(Pad, pivotY, width - Pad, pivotY, baseline);
            for (var k = 0; k < perRow && row * perRow + k < sprites.Count; k++)
            {
                var i = row * perRow + k;
                var (name, r, pv) = sprites[i];
                var (w, h) = ((float)(r[2] * stripScale), (float)(r[3] * stripScale));
                var cx = Pad + k * slot + slot / 2f;
                var dest = SKRect.Create(cx - (float)(pv[0] * w), pivotY - (float)((1 - pv[1]) * h), w, h);
                Checker(canvas, dest);
                var src = SKRect.Create((float)r[0], (float)(before.Height - r[1] - r[3]), (float)r[2], (float)r[3]);
                using (var image = SKImage.FromBitmap(after is not null && name == edited ? after : before))
                    canvas.DrawImage(image, src, dest, stripScale >= 1 ? new SKSamplingOptions(SKFilterMode.Nearest) : new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
                if (name == edited)
                {
                    using var mark = new SKPaint { Color = Edited, Style = SKPaintStyle.Stroke, StrokeWidth = 2 };
                    canvas.DrawRect(dest, mark);
                }
                Label(canvas, (i + 1).ToString(), cx - 6, (float)(y0 + above + below + 16), small, name == edited ? Edited : SKColors.White);
            }
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var data = bmp.Encode(SKEncodedImageFormat.Png, 100);
        File.WriteAllBytes(path, data.ToArray());
    }

    /// <summary>Unity's sprites as Inspect.cs reported them, in clip order.</summary>
    public static List<(string Name, double[] Rect, double[] Pivot)> Sprites(IEnumerable<(string Name, string Rect, string Pivot)> sprites) =>
        sprites.Select(s => (s.Name, JsonSerializer.Deserialize<double[]>(s.Rect)!, JsonSerializer.Deserialize<double[]>(s.Pivot)!)).ToList();

    private static void Checker(SKCanvas canvas, SKRect r)
    {
        using var light = new SKPaint { Color = new SKColor(90, 90, 96) };
        using var dark = new SKPaint { Color = new SKColor(70, 70, 76) };
        canvas.Save();
        canvas.ClipRect(r);
        for (var y = r.Top; y < r.Bottom; y += 8)
        for (var x = r.Left; x < r.Right; x += 8)
            canvas.DrawRect(SKRect.Create(x, y, 8, 8), ((int)((x - r.Left) / 8) + (int)((y - r.Top) / 8)) % 2 == 0 ? light : dark);
        canvas.Restore();
    }

    private static void Label(SKCanvas canvas, string s, float x, float y, SKFont font, SKColor colour)
    {
        using var back = new SKPaint { Color = new SKColor(0, 0, 0, 170) };
        canvas.DrawRect(SKRect.Create(x - 1, y - 10, font.MeasureText(s) + 3, 13), back);
        using var fore = new SKPaint { Color = colour, IsAntialias = true };
        canvas.DrawText(s, x, y, SKTextAlign.Left, font, fore);
    }
}
