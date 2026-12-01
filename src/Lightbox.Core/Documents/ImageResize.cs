namespace Lightbox.Core.Documents;

/// <summary>
/// Rescales the two things in a document that are pixels rather than
/// instructions: a frame's imported baseline image and a smudge stroke's
/// baked sample.
/// </summary>
/// <remarks>
/// Declared here and implemented in <c>Lightbox.Raster</c> because
/// <c>Lightbox.Core</c> carries no rendering. It exists so that
/// <see cref="ImageResize"/> can be honest about the parts of the record it
/// cannot scale by arithmetic, rather than leaving them at the old size and
/// producing a document that renders wrong in two specific places.
/// </remarks>
public interface IPixelResampler
{
    /// <summary>
    /// Resample a base64 PNG by the given factors, or return null if it
    /// cannot be decoded — in which case the caller drops it rather than
    /// keeping pixels at the wrong scale.
    /// </summary>
    string? Resample(string pngBase64, double scaleX, double scaleY);
}

/// <summary>
/// Scaling the artwork itself: every coordinate, every brush size, and the
/// paper along with them.
/// </summary>
/// <remarks>
/// <para>
/// <b>This is the operation that is allowed to change the grain, and
/// <see cref="CanvasResize"/> is the one that is not.</b> The line between
/// them is worth stating because it looks arbitrary and is not: every dab
/// dynamic is seeded from the bits of a dab's position through
/// <c>Hash01</c>, so multiplying coordinates re-rolls scatter, size, flow,
/// roundness, rotation and the three colour jitters everywhere. When the
/// artist rescales the art, that is a change to the art and the mark is
/// allowed to come back different — Q26's finding, that the grain belongs to
/// the canvas. When the artist only changes the size of the paper, nothing
/// about the drawing changed and re-rolling it would be pure loss.
/// </para>
/// <para>
/// <b>Invariant 7 is not what this breaks.</b> That invariant governs
/// <em>rendering</em> the same document larger — "render bigger by scaling
/// the surface, never the geometry" — and the reason is that a 2× render must
/// be a sharper picture of the same mark. An authored rescale is a different
/// request: the artist is asking for a different document, and keeping one
/// document space is what makes a 10 px brush still mean 10 px afterwards. A
/// stored scale factor applied at render time was the alternative, and it was
/// rejected because it makes authoring space and document space diverge
/// permanently for every path that reads pixels.
/// </para>
/// <para>
/// <b>Every coordinate in the record belongs here.</b> Same rule and same
/// failure mode as <see cref="Stroke.Clone"/>: a field added to the document
/// and not added here does not fail a build or a test, it goes quiet and
/// leaves one thing in the wrong place. The list is exhaustive rather than
/// "the ones that matter", and <c>ImageResizeTests</c> asserts against the
/// model's own property lists — the scene's, and those of the document, a
/// frame, a stroke, a rig, a bone, a pin, a text element and an effect — so
/// that adding a coordinate to any of them without handling it here is
/// caught. It read the scene alone until B462, and seven things slipped past
/// it on the other types.
/// </para>
/// </remarks>
public static class ImageResize
{
    /// <summary>
    /// A non-uniform rescale cannot honestly scale a brush, because a dab has
    /// one diameter and no axes. The geometric mean is the compromise: an
    /// unlinked resize moves the geometry exactly and the marks by the average
    /// of the two factors, so a 2×1 rescale gives correctly-placed strokes
    /// drawn about 1.41× wider rather than strokes that miss their own
    /// outline. Uniform rescales — the default, and what the dialog links by
    /// default — are unaffected, since the mean of two equal factors is the
    /// factor.
    /// </summary>
    private static double MarkScale(double scaleX, double scaleY) =>
        Math.Sqrt(Math.Abs(scaleX) * Math.Abs(scaleY));

    /// <summary>
    /// The scale factors that take a scene to a target size. Public so the
    /// dialog can show them and the preview can use them without editing.
    /// </summary>
    public static (double X, double Y) FactorsFor(Scene scene, int newWidth, int newHeight) =>
        (newWidth / (double)scene.Width, newHeight / (double)scene.Height);

    /// <summary>
    /// Scale the whole document to <paramref name="newWidth"/> ×
    /// <paramref name="newHeight"/>, optionally setting the document's
    /// resolution at the same time.
    /// </summary>
    /// <param name="ppi">
    /// The new pixels-per-inch, or null to leave it alone. Setting it never
    /// resamples anything by itself — it is metadata travelling beside the
    /// pixel size, not a second way of asking for a resize.
    /// </param>
    /// <returns>False, changing nothing, if the request is not a size or asks
    /// for exactly what the document already is.</returns>
    public static bool Apply(
        Doc doc, int newWidth, int newHeight, IPixelResampler resampler, int? ppi = null,
        Func<string, string, double?>? effectLengths = null)
    {
        var scene = doc.Scene;
        if (newWidth < 1 || newHeight < 1) return false;

        var sizeChanged = newWidth != scene.Width || newHeight != scene.Height;
        var ppiChanged = ppi is { } p && p != scene.Ppi && p > 0;
        if (!sizeChanged && !ppiChanged) return false;

        if (ppi is { } newPpi && newPpi > 0) scene.Ppi = newPpi;
        if (!sizeChanged) return true;

        var (sx, sy) = FactorsFor(scene, newWidth, newHeight);
        var mark = MarkScale(sx, sy);

        // The paper. The origin scales with everything else so that a document
        // that was grown leftward keeps its drawing in the same place relative
        // to the paper after a rescale.
        scene.Width = newWidth;
        scene.Height = newHeight;
        scene.OriginX = Scaled(scene.OriginX, sx);
        scene.OriginY = Scaled(scene.OriginY, sy);

        // Each drawing once, however many cels hold it. A hold is one Frame
        // standing in several cels — an effect baked on 2s is stored that way
        // — and walking the cels scaled it once for each: twice the image,
        // four times the smoke (B463). By identity, not by id: two drawings
        // are the same drawing only when they are the same object.
        var scaled = new HashSet<Frame>(ReferenceEqualityComparer.Instance);
        foreach (var layer in scene.Layers)
        {
            foreach (var cel in layer.Cels)
                if (cel.Frame is { } frame && scaled.Add(frame))
                    ScaleFrame(frame, sx, sy, mark, resampler);
            // The mask is a drawing like any other (Q147) and it lives on the
            // layer, not in a cel — left unscaled, the content would slide
            // out from under its own carve.
            if (layer.Mask is { } mask && scaled.Add(mask.Frame)) ScaleFrame(mask.Frame, sx, sy, mark, resampler);

            // A keyed move is a distance on the paper and the pivot a place on
            // it (Q305), so both follow the marks. Turn and scale are ratios
            // and stay — the same limit an angled guide has under a
            // non-uniform rescale.
            if (layer.Motion is { } motion)
            {
                if (motion.PivotX is { } px) motion.PivotX = LayerMotionOps.BoundPivot(px * sx);
                if (motion.PivotY is { } py) motion.PivotY = LayerMotionOps.BoundPivot(py * sy);
                ScaleParam(motion.X, sx);
                ScaleParam(motion.Y, sy);
            }
        }

        foreach (var region in doc.ClipRegions.Values)
        {
            foreach (var contour in region.Contours) ScalePoints(contour, sx, sy);
            // Feather is a radius in pixels, so it follows the marks rather
            // than either axis.
            region.Feather *= mark;
        }

        if (scene.Guides is { } guides)
            foreach (var guide in guides)
            {
                guide.X *= sx;
                guide.Y *= sy;
                // Grid spacing is a distance, not a position. Angle is not a
                // length and does not scale — though a non-uniform rescale
                // does shear an angled guide off its old line, which is a
                // known and accepted limit of unlinking the axes.
                guide.Spacing *= mark;
            }

        if (scene.Camera is { } camera)
            foreach (var key in camera.Keys)
            {
                key.X *= sx;
                key.Y *= sy;
                // Zoom is left as it is, by the owner's decision (Q257) and
                // against the recommendation. It maps document pixels to
                // output pixels, so after a doubling the same key frames half
                // the width of the drawing it did, and the shots of a resized
                // document are re-keyed by hand. Output size is the
                // deliverable's resolution and is left alone either way.
            }

        if (scene.Pivot is { } pivot)
        {
            pivot.X *= sx;
            pivot.Y *= sy;
        }

        if (scene.Symmetry is { } symmetry)
        {
            // The axis centre is a place on the paper, so it follows the
            // paper. The angle, the order and the mirror flag are not lengths
            // and do not scale — a non-uniform rescale shears an angled axis
            // off its old line, the same accepted limit an angled guide has.
            // Strokes already painted carry their own copy of the axis, and
            // ScaleFrame moves those with the marks they belong to.
            symmetry.CenterX *= sx;
            symmetry.CenterY *= sy;
        }

        // Every rig, not `doc.Armature` — that is the first one, and a second
        // character's skeleton was left at the old size under a drawing and a
        // pose track that had both been rescaled (B447).
        foreach (var armature in doc.Rigs)
            foreach (var bone in armature.Bones)
            {
                bone.X *= sx;
                bone.Y *= sy;
                // Length is a distance along the bone, so it follows the
                // marks. Rotation is not a length and does not scale — a
                // non-uniform rescale shears a rotated chain off its old
                // line, the same accepted limit an angled guide has. A
                // uniform rescale (the linked default) is exact, because
                // uniform scale commutes with rotation.
                bone.Length *= mark;
                // A joint zone the artist set is a distance along the limb
                // like the length it is measured against (B447). The default
                // is a quarter of the shorter bone, so it follows the lengths
                // by itself — down to its two-pixel floor, which is a number
                // in the code and stays two pixels at any size.
                if (bone.JointZone is { } zone) bone.JointZone = zone * mark;
            }

        // Pins are places on the drawing, on every rig that has any. A starch
        // pin's reach and the mesh's spacing are distances on the drawing, so
        // they follow the marks — the same pin stiffens the same patch, and
        // the mesh keeps the same cells over the same lines.
        foreach (var rig in doc.Rigs)
        {
            if (rig.Pins is { } pins)
                foreach (var pin in pins)
                {
                    pin.X *= sx;
                    pin.Y *= sy;
                    if (pin.Extent is { } extent) pin.Extent = extent * mark;
                }
            if (rig.PinCell is { } cell) rig.PinCell = cell * mark;
        }

        // Set type and baked effects are ordinary strokes, scaled with every
        // other stroke above. Beside them the document keeps what they were
        // made from, so a sentence can be retyped and an effect baked again —
        // and those records hold places and sizes on the paper too. Left
        // behind, the drawing looks right until the first edit, which sets
        // the type or bakes the smoke at the old size in the old place (B462).
        if (doc.Texts is { } texts)
            foreach (var text in texts.Values)
            {
                text.X *= sx;
                text.Y *= sy;
                // The em and the leading are sizes of marks, like a brush's:
                // one number each, so an uneven rescale takes the mark's.
                // Tracking is thousandths of an em and means the same at any size.
                text.Size *= mark;
                if (text.LineHeight is { } leading) text.LineHeight = leading * mark;
            }

        if (doc.Sims is { } sims)
            foreach (var sim in sims.Values)
            {
                // The grid stays the grid: the same cells, each cell bigger,
                // over the same part of the drawing. Emitters, wind and the
                // solver's numbers are measured in cells and do not move.
                //
                // A cell is square, so it has one size and takes the mark's
                // factor; the grid is then placed by its middle, which is a
                // place on the paper and takes the axis factors. Scaled
                // evenly that is simply the corner moving with everything
                // else. Scaled unevenly, moving the corner alone would slide
                // the whole effect off the smoke it had already drawn — the
                // adversary measured 47 px on a small fire — where this keeps
                // it centred on it, the right size on average.
                var (halfWide, halfHigh) = (sim.GridWidth / 2.0 * sim.Scale, sim.GridHeight / 2.0 * sim.Scale);
                sim.OriginX = (sim.OriginX + halfWide) * sx - halfWide * mark;
                sim.OriginY = (sim.OriginY + halfHigh) * sy - halfHigh * mark;
                sim.Scale *= mark;
                // What the bake draws with is in document pixels, like any
                // stroke's brush.
                if (sim.Particles is { } particles) particles.Size *= mark;
                // An effect with no pen of its own draws with the default
                // brush, which is the same six pixels at any size of document:
                // its outlines on the paper were just scaled, and a re-bake
                // would draw them at six again. So it is given the pen it was
                // using, at the size it now needs (Q257). That writes a key
                // the element did not have — after a resize the default is no
                // longer what it draws with.
                var outline = sim.OutlineBrush ??= new BrushSettings();
                outline.Size *= mark;
                outline.TextureScale *= mark;
                ScaleMedium(outline, mark);
            }

        // Effects re-render live, so a length left behind shows at once: a
        // blur half as soft against a doubled drawing, a shadow half as far
        // from it (B466). Which parameters are lengths is the effect
        // registry's to say — Core does not render and does not know — so the
        // caller passes it in, and with no word nothing is touched. A length
        // points anywhere, so it takes the mark's one factor, keys and all.
        // What the caller answers is the least the length may be scaled down
        // to (Q263): an effect that stops working below a radius of two is not
        // shrunk through it. Nothing stops a length growing — a slider's end
        // is the slider's, and the renderer takes any size.
        if (effectLengths is not null)
        {
            ScaleEffects(scene.Effects, effectLengths, mark);
            foreach (var layer in scene.Layers) ScaleEffects(layer.Effects, effectLengths, mark);
        }

        if (scene.PoseTrack is { } poses)
            foreach (var key in poses.Keys)
                foreach (var pose in key.Bones.Values)
                {
                    // A pose's translation is a distance in its parent's
                    // frame; its rotation, like the bone's, is not a length.
                    pose.X *= sx;
                    pose.Y *= sy;
                }

        if (scene.References is { } references)
            foreach (var strip in references)
            {
                // Where the reference sits over the drawing, and how big it is
                // drawn — the cells are coordinates inside the source sheet
                // and must not move.
                strip.OffsetX *= sx;
                strip.OffsetY *= sy;
                strip.Scale *= mark;
                // Except a cell's nudge: it registers one frame of the
                // reference against the drawing, in document pixels, added
                // outside the strip's scale — so it moves with the drawing.
                foreach (var cell in strip.Cells)
                {
                    cell.Dx *= sx;
                    cell.Dy *= sy;
                }
            }

        return true;
    }

    /// <summary>
    /// A simulated medium's paper grain is in document pixels and is read every
    /// time the stroke renders, so an enlarged painting re-rendered on a finer
    /// tooth than it was painted on (Q257). It is a size of a mark and takes
    /// the mark's factor, as the brush's texture scale does. An untouched
    /// medium is left untouched: scaling its grain would make it "used", and
    /// an unused medium is what keeps twenty-one keys off every stroke.
    /// </summary>
    private static void ScaleMedium(BrushSettings brush, double mark)
    {
        if (brush.Medium.IsUntouched()) return;
        brush.Medium.PaperScale *= mark;
    }

    private static void ScaleEffects(
        Lightbox.Core.Effects.EffectStack? stack, Func<string, string, double?> leastOf, double mark)
    {
        if (stack is null) return;
        foreach (var use in stack.Uses)
            foreach (var (key, param) in use.Params)
            {
                if (leastOf(use.Kind, key) is not { } least) continue;
                param.Value = Scaled(param.Value);
                if (param.Keys is { } keys)
                    foreach (var k in keys) k.Value = Scaled(k.Value);

                // Stopped at the least only when the resize is what would take
                // it through: a value a file already had below it is scaled
                // like any other, not quietly raised.
                double Scaled(double value) =>
                    value >= least && value * mark < least ? least : value * mark;
            }
    }

    private static void ScaleParam(Effects.EffectParam? param, double s)
    {
        if (param is null) return;
        // Bounded as it is scaled, so a resize cannot push a key past what a
        // save can write (sensitivity S2).
        param.Value = LayerMotionOps.Bound(LayerChannel.X, param.Value * s);
        if (param.Keys is { } keys)
            foreach (var key in keys) key.Value = LayerMotionOps.Bound(LayerChannel.X, key.Value * s);
    }

    private static void ScaleFrame(
        Frame frame, double sx, double sy, double mark, IPixelResampler resampler)
    {
        // A drawn joint fix is offsets from a stroke's rest points — distances
        // on the paper, one per control point. The points below are scaled; a
        // fix left behind corrects the joint by the old amount (B447). The
        // angle it belongs to is not a length.
        if (frame.Correctives is { } correctives)
            foreach (var corrective in correctives)
                foreach (var stop in corrective.Stops)
                    foreach (var correction in stop.Strokes)
                        for (var i = 0; i < correction.Offsets.Count; i++)
                            correction.Offsets[i] = new PointOffset(
                                correction.Offsets[i].X * sx, correction.Offsets[i].Y * sy);

        ScaleStrokes(frame.Strokes, sx, sy, mark, resampler);

        if (frame.PngBase64 is { Length: > 0 } baseline)
            frame.PngBase64 = resampler.Resample(baseline, sx, sy);

        if (frame.Placements is { } placements)
            foreach (var placement in placements)
            {
                placement.X *= sx;
                placement.Y *= sy;
                // A symbol keeps its own coordinate space — it is shared, and
                // rescaling this document must not reach into it. The
                // placement's scale is where the change belongs.
                placement.ScaleX *= sx;
                placement.ScaleY *= sy;
            }

        if (frame.Anchors is { } anchors)
            foreach (var id in anchors.Keys.ToList())
                // `with`, so the angle is carried: rotation is not a length
                // and does not scale — the same accepted limit an angled
                // guide and a bone have under a non-uniform stretch.
                anchors[id] = anchors[id] with { X = anchors[id].X * sx, Y = anchors[id].Y * sy };

        if (frame.Shapes is { } shapes)
            foreach (var id in shapes.Keys.ToList())
            {
                var box = shapes[id];
                shapes[id] = box with { X = box.X * sx, Y = box.Y * sy, W = box.W * sx, H = box.H * sy };
            }
    }

    /// <summary>
    /// Every stroke in a list, and — through a group — every stroke in the
    /// lists inside it (Q265).
    /// </summary>
    /// <remarks>
    /// A group is a merged layer's drawing kept in one entry, so it is scaled
    /// as that layer would have been: its strokes here, its baseline by the
    /// resampler, its mask as the drawing a mask is. The entry has no points
    /// of its own, which is why a walk of the top of the list alone leaves the
    /// whole merged drawing behind.
    /// </remarks>
    private static void ScaleStrokes(
        List<Stroke> strokes, double sx, double sy, double mark, IPixelResampler resampler)
    {
        foreach (var stroke in strokes)
        {
            ScalePoints(stroke.Points, sx, sy);
            if (stroke.Holes is { } holes)
                foreach (var hole in holes) ScalePoints(hole, sx, sy);
            // The bind-pose seed path is coordinates like the points above it.
            // Weights are ratios and stay; an authored rescale re-rolls the
            // grain anyway (Q26), so the seeds moving with the art is right.
            if (stroke.RestPoints is { } rest) ScalePoints(rest, sx, sy);
            // A pen path is the second description of the points above, and
            // the two must never disagree (StrokePath): its nodes are places
            // and its handles are offsets from them, so all six numbers take
            // the axis factors. A curve mapped that way is the mapped curve —
            // Beziers are affine — so the line the nodes draw is still the
            // line on the paper, and moving a node later redraws it from the
            // right size (B462).
            if (stroke.Path is { } path)
                for (var i = 0; i < path.Nodes.Count; i++)
                {
                    var node = path.Nodes[i];
                    path.Nodes[i] = node with
                    {
                        X = node.X * sx, Y = node.Y * sy,
                        InX = node.InX * sx, InY = node.InY * sy,
                        OutX = node.OutX * sx, OutY = node.OutY * sy,
                    };
                }
            // The axis a stroke was painted under is a place on the paper too
            // (B379): left behind, the mark's points sat at the new scale while
            // the centre it reflects about stayed at the old one, and the copy
            // re-rendered in the wrong place. Angle, order and mirror are not
            // lengths — the same accepted shear as an angled guide.
            if (stroke.Symmetry is { } symmetry)
            {
                symmetry.CenterX *= sx;
                symmetry.CenterY *= sy;
            }
            // The tile is a rectangle on the paper, so all four of its numbers
            // follow the paper — a mark that wrapped at the old right edge
            // wraps at the new one.
            if (stroke.Wrap is { } wrap)
            {
                wrap.Left *= sx;
                wrap.Top *= sy;
                wrap.Width *= sx;
                wrap.Height *= sy;
            }

            // Size and TextureScale are the brush's own settings in document
            // pixels; a medium's paper grain is the third, and ScaleMedium
            // has it. Spacing, smudge length and radius, minimum diameter and
            // every jitter are fractions of one of them and therefore already
            // scale.
            stroke.Brush.Size *= mark;
            stroke.Brush.TextureScale *= mark;
            ScaleMedium(stroke.Brush, mark);

            if (stroke.Baked is { PngBase64.Length: > 0 } baked)
            {
                var resampled = resampler.Resample(baked.PngBase64, sx, sy);
                // A NEW sample, never the old one edited (B380). Stroke.Clone
                // shares the sample on purpose — it can be a megabyte — so the
                // undo snapshot's stroke holds this very object, and editing
                // it in place resized the snapshot's pixels too: undo brought
                // the old points back under re-placed, resampled pixels.
                stroke.Baked = resampled is null
                    ? null
                    : new BakedSample
                    {
                        PngBase64 = resampled,
                        X = (int)Math.Round(baked.X * sx),
                        Y = (int)Math.Round(baked.Y * sy),
                    };
            }

            if (stroke.Group is { } group)
            {
                ScaleStrokes(group.Strokes, sx, sy, mark, resampler);
                if (group.PngBase64 is { Length: > 0 } under)
                    group.PngBase64 = resampler.Resample(under, sx, sy);
                if (group.Mask is { } mask) ScaleFrame(mask.Frame, sx, sy, mark, resampler);
            }
        }
    }

    private static void ScalePoints(List<StrokePoint> points, double sx, double sy)
    {
        for (var i = 0; i < points.Count; i++)
        {
            var p = points[i];
            // Pressure is not a coordinate.
            points[i] = p with { X = p.X * sx, Y = p.Y * sy };
        }
    }

    /// <summary>
    /// Scale a nullable origin and keep it null when it lands on zero, so a
    /// rescale never introduces the key that <see cref="Scene.OriginX"/> is
    /// nullable to keep out.
    /// </summary>
    private static int? Scaled(int? origin, double scale)
    {
        if (origin is not { } value) return null;
        var scaled = (int)Math.Round(value * scale);
        return scaled == 0 ? null : scaled;
    }
}
