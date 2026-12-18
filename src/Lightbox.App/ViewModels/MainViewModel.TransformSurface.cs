using Lightbox.Raster;
using SkiaSharp;

namespace Lightbox.App.ViewModels;

/// <summary>
/// A transform preview moved from stroke coordinates onto the surface (B516).
/// </summary>
/// <remarks>
/// <para>
/// The gizmo works where the record is written: its matrix, its band crops, its
/// cage mesh and the ramp's boxes are all in stroke coordinates, because that is
/// what a commit maps. The preview is drawn somewhere else — the moving and
/// staying bitmaps, the repaint regions and the ants are in <b>surface</b>
/// pixels, the record moved by the page's corner. On a page grown left or up
/// that corner is not zero, and handing a stroke-space matrix to the surface
/// repainted the region where the drawing would have been on an ungrown page: the
/// drag showed nothing until release, and a turn or a scale pivoted about the
/// wrong point.
/// </para>
/// <para>
/// A stroke point <c>p</c> is at <c>p - c</c> on the surface, so a stroke-space
/// map <c>M</c> is <c>T(-c) · M · T(c)</c> there. Every helper returns its input
/// untouched at a zero corner — the case every document that never grew is in —
/// so an ordinary drag pays nothing and allocates nothing for this.
/// </para>
/// </remarks>
public partial class MainViewModel
{
    private SKMatrix OnSurface(SKMatrix matrix)
    {
        var corner = PaperCorner;
        if (corner.X == 0 && corner.Y == 0) return matrix;
        return SKMatrix.CreateTranslation(-corner.X, -corner.Y)
            .PreConcat(matrix)
            .PreConcat(SKMatrix.CreateTranslation(corner.X, corner.Y));
    }

    private SKMatrix? OnSurface(SKMatrix? matrix) => matrix is { } m ? OnSurface(m) : null;

    private SKRect OnSurface(SKRect rect)
    {
        var corner = PaperCorner;
        rect.Offset(-corner.X, -corner.Y);
        return rect;
    }

    private SKRectI OnSurface(SKRectI rect)
    {
        var corner = PaperCorner;
        rect.Offset(-corner.X, -corner.Y);
        return rect;
    }

    /// <summary>The band passes, with the crop taken from the surface and landed on it.</summary>
    /// <remarks>
    /// <b>Not the conjugation the whole-page matrix gets.</b> A band pass draws its
    /// crop from the origin (<c>CanvasControl.TransformBands</c>), so its matrix
    /// reads crop-local coordinates and writes stroke coordinates: only the output
    /// moves, <c>T(-c) · M</c>. Conjugating it as well put a stretched band
    /// <c>(scale - 1) × corner</c> away from the drawing — exact at scale 1, which
    /// is why a plain drag looked right (the adversary's find, B516).
    /// </remarks>
    private IReadOnlyList<(SKRectI Source, SKMatrix Matrix)> OnSurface(
        IReadOnlyList<(SKRectI Source, SKMatrix Matrix)> passes)
    {
        var corner = PaperCorner;
        if (passes.Count == 0 || (corner.X == 0 && corner.Y == 0)) return passes;
        var landing = SKMatrix.CreateTranslation(-corner.X, -corner.Y);
        var moved = new (SKRectI Source, SKMatrix Matrix)[passes.Count];
        for (var i = 0; i < passes.Count; i++)
        {
            moved[i] = (OnSurface(passes[i].Source), landing.PreConcat(passes[i].Matrix));
        }
        return moved;
    }

    /// <summary>
    /// The mesh with both its landing positions and its texture coordinates
    /// moved: the texture is the moving bitmap, which is a surface bitmap too.
    /// </summary>
    private PassMesh? OnSurface(PassMesh? mesh)
    {
        var corner = PaperCorner;
        if (mesh is null || (corner.X == 0 && corner.Y == 0)) return mesh;
        return mesh with
        {
            Positions = Moved(mesh.Positions, corner),
            Texs = Moved(mesh.Texs, corner),
        };

        static SKPoint[] Moved(SKPoint[] points, SKPointI corner)
        {
            var moved = new SKPoint[points.Length];
            for (var i = 0; i < points.Length; i++)
            {
                moved[i] = new SKPoint(points[i].X - corner.X, points[i].Y - corner.Y);
            }
            return moved;
        }
    }
}
