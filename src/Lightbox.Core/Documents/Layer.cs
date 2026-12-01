using System.Text.Json;
using System.Text.Json.Serialization;

namespace Lightbox.Core.Documents;

public enum LayerKind
{
    Painted,
    Vector,
}

/// <summary>
/// How a layer composites over the layers below it (Photoshop-style).
/// Render-time only: layer pixels are stored un-blended, so the stroke
/// record stays the single source of truth.
/// </summary>
public enum LayerBlendMode
{
    Normal,
    Multiply,
    Screen,
    Overlay,
    Darken,
    Lighten,
    ColorDodge,
    ColorBurn,
    HardLight,
    SoftLight,
    Difference,
    Exclusion,
    Hue,
    Saturation,
    Color,
    Luminosity,
}

/// <summary>
/// A cel on the timeline. <c>Frame == null</c> means "hold the previous
/// exposed frame" — the classic exposure-sheet model.
/// </summary>
public sealed class Cel
{
    /// <summary>
    /// Keys a newer build wrote that this one does not know, carried through
    /// untouched so a save here does not drop them (Q230). Null unless a file
    /// supplied some; never edited, so a clone may share it.
    /// </summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Unknown { get; set; }

    public Frame? Frame { get; set; }

    /// <summary>A copy holding no reference in common with this one.</summary>
    /// <param name="frame">How the drawing is copied; see <see cref="Doc.Clone"/>.</param>
    public Cel Clone(Func<Frame, Frame>? frame = null)
    {
        var copy = (Cel)MemberwiseClone();
        copy.Frame = Frame is null ? null : frame?.Invoke(Frame) ?? Frame.Clone();
        return copy;
    }
}

/// <summary>
/// A layer folder: an item in the layer stack that holds layers and other
/// folders, or nothing. Its visibility and lock gate everything inside it, at
/// any depth. Members stay ordinary layers in Scene.Layers (contiguous, kept
/// so by the folder operations) — compositing order is unchanged.
/// </summary>
/// <remarks>
/// <para>
/// <b>Where a folder sits (Q204).</b> A folder holding layers, at any depth,
/// sits where those layers are — the same rule folders have always had, which
/// is why a file from before nesting loads as it was. Only a folder with no
/// layers anywhere inside it has no layers to place it, and that one records
/// its slot in <see cref="Under"/>. <see cref="FolderTree"/> owns both rules.
/// </para>
/// <para>
/// Both new fields are null in every document that has neither a nested nor
/// an empty folder, so such a document writes no key it did not write before.
/// </para>
/// </remarks>
public sealed class LayerGroup
{
    /// <summary>
    /// Keys a newer build wrote that this one does not know, carried through
    /// untouched so a save here does not drop them (Q230). Null unless a file
    /// supplied some; never edited, so a clone may share it.
    /// </summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Unknown { get; set; }

    public string Id { get; set; } = Ids.NewId("group");

    public string Name { get; set; } = "Folder";

    public bool Visible { get; set; } = true;

    /// <summary>Locking a folder locks every layer inside it.</summary>
    public bool Locked { get; set; }

    /// <summary>What a folder with no colour of its own, and no parent with one, shows.</summary>
    public const string DefaultColor = "#4a6ea9";

    /// <summary>
    /// The colour chosen for this folder in the docker (hex), or null — and
    /// absent from the file — when none was: it then shows its parent's, which
    /// <see cref="FolderTree.ColorOf(Scene, LayerGroup)"/> resolves.
    /// </summary>
    /// <remarks>
    /// Null rather than a default, because "this folder is blue" and "this
    /// folder never chose" have to be different things for a subfolder to
    /// follow its parent. A file from before this wrote a colour on every
    /// folder and reads back as it was written: those folders chose.
    /// </remarks>
    public string? Color { get; set; }

    /// <summary>Docker-only view preference (not undoable).</summary>
    public bool Collapsed { get; set; }

    /// <summary>
    /// Folded on the Timeline and the X-sheet (Q227): the folder shows as one
    /// summary row there and the layers inside it have none. Its own state,
    /// apart from <see cref="Collapsed"/> — the Layers docker's — because the
    /// two are folded for different reasons. A view preference, not undoable.
    /// </summary>
    /// <remarks>
    /// Nullable so that it is absent unless used: true when folded, null — and
    /// no key in the file — otherwise. Never false.
    /// </remarks>
    public bool? SheetCollapsed { get; set; }

    /// <summary>
    /// Pinned to the Timeline and the X-sheet (Q227): with the scene's
    /// <see cref="Scene.SheetPinnedOnly"/> on, the folder and everything inside
    /// it keep their rows. True or null, never false, so it is absent unless used.
    /// </summary>
    public bool? SheetPinned { get; set; }

    /// <summary>The folder this one is inside, or null at the top level.</summary>
    public string? ParentId { get; set; }

    /// <summary>
    /// For a folder with no layers anywhere inside it: the id of the layer
    /// directly above its slot in <see cref="Scene.Layers"/>, or null for the
    /// top of its parent. Ignored, and cleared, once the folder holds a layer.
    /// </summary>
    public string? Under { get; set; }

    /// <summary>
    /// The layer whose top edge is this folder's <b>shape</b> (Q215): every
    /// layer above it in the folder shows only where the layers from the
    /// folder's bottom up to and including it have content — Krita's inherit
    /// alpha, set once for the folder rather than on each layer above. Null,
    /// and absent, on every folder that does not keep its layers inside.
    /// </summary>
    /// <remarks>
    /// An id rather than a flag on the layer, so a folder has one shape at
    /// most and the docker can say which. The shape is everything up to that
    /// layer — the union, so one shading layer stays inside skin, hair and
    /// cloth flats together. An id that no longer names a layer inside this
    /// folder carves nothing, and <see cref="FolderTree.Settle"/> clears it.
    /// </remarks>
    public string? ShapeLayerId { get; set; }

    /// <summary>
    /// Set by an edit that put this folder in its slot on purpose, so
    /// <see cref="FolderTree.Settle"/> takes the slot as given rather than
    /// keeping the old one. Never saved, and cleared by the settle that reads it.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    internal bool PlacedByEdit { get; set; }

    /// <summary>A copy holding no reference in common with this one.</summary>
    public LayerGroup Clone() => (LayerGroup)MemberwiseClone();
}

/// <summary>
/// A set of layers that are one drawing — lines, colour, details, effects —
/// declared once so they behave as one.
/// </summary>
/// <remarks>
/// <para>
/// <b>A link is not a folder.</b> A folder is where layers <em>sit</em>; a link
/// is what they <em>are</em> to each other, and the two are wanted in different
/// combinations often enough that collapsing them would cost more than it saves
/// — a link spanning two folders is an ordinary thing to want, and a folder
/// whose members are unrelated is the ordinary case.
/// </para>
/// <para>
/// <b>What travels is opt-in, per property</b> (Q90). The answer taken was a
/// general link rather than a bone-specific one, and the price of a general
/// link is that every property has to answer what inheriting it means — so a
/// link made to rig a character must not quietly start sharing alpha lock.
/// Each travelling property is a nullable flag, absent until switched on.
/// </para>
/// <para>
/// <b>It holds across every frame</b>, because it is a property of the layer
/// structure rather than of a drawing. That is the half that matters: binding
/// a two-layer character over two hundred frames was four hundred manual
/// operations, and a link is one.
/// </para>
/// </remarks>
public sealed class LayerLink
{
    /// <summary>
    /// Keys a newer build wrote that this one does not know, carried through
    /// untouched so a save here does not drop them (Q230). Null unless a file
    /// supplied some; never edited, so a clone may share it.
    /// </summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Unknown { get; set; }

    public string Id { get; set; } = Ids.NewId("link");

    public string Name { get; set; } = "Linked";

    /// <summary>Accent colour in the docker (hex), so a link reads at a glance.</summary>
    public string Color { get; set; } = "#c98a3a";

    /// <summary>
    /// Whether rig binding travels this link: every member follows the bone
    /// any one of them names. Null — and absent — until switched on.
    /// </summary>
    public bool? Bones { get; set; }

    /// <summary>Whether rig binding travels this link. Derived; never serialized.</summary>
    [JsonIgnore] public bool CarriesBones => Bones == true;

    /// <summary>Whether alpha lock travels this link.</summary>
    public bool? Alpha { get; set; }

    /// <summary>Whether alpha lock travels this link. Derived; never serialized.</summary>
    [JsonIgnore] public bool CarriesAlpha => Alpha == true;

    /// <summary>Whether visibility travels this link — hide the lines, hide the colour.</summary>
    public bool? Visibility { get; set; }

    /// <summary>Whether visibility travels this link. Derived; never serialized.</summary>
    [JsonIgnore] public bool CarriesVisibility => Visibility == true;

    /// <summary>A copy holding no reference in common with this one.</summary>
    public LayerLink Clone() => (LayerLink)MemberwiseClone();
}

/// <summary>
/// A painted alpha mask on a layer: where the mask's drawing has coverage,
/// the layer shows; where it has none, the layer hides.
/// </summary>
/// <remarks>
/// <para>
/// <b>The mask is strokes, like everything else</b> (Q147). It holds an
/// ordinary <see cref="Documents.Frame"/> whose strokes render to a single
/// alpha channel through the one pixel path, so a mask is deterministic,
/// undoable, replayable and reachable by the inbetweener for free — and
/// invariant 1 keeps no exceptions. There is no white-reveals/black-conceals
/// convention to learn: painting shows, erasing hides, exactly as the brush
/// already behaves everywhere.
/// </para>
/// <para>
/// <b>One drawing, held across the whole timeline</b> (Q148). The animated
/// case is a clipping-mask arrangement — the matte is an ordinary layer that
/// animates with the existing cel machinery — so the mask carries no cels, no
/// exposure and nothing new for the sheet. The block is nullable on the layer
/// and absent until authored, so per-frame masks later are an addition inside
/// it rather than a migration.
/// </para>
/// <para>
/// <see cref="Disabled"/> and <see cref="Inverted"/> are nullable so a fresh
/// mask writes only its drawing — the camera's rule, applied inside the block
/// as well as to it.
/// </para>
/// </remarks>
public sealed class LayerMask
{
    /// <summary>
    /// Keys a newer build wrote that this one does not know, carried through
    /// untouched so a save here does not drop them (Q230). Null unless a file
    /// supplied some; never edited, so a clone may share it.
    /// </summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Unknown { get; set; }

    /// <summary>The mask's drawing. Coverage is opacity.</summary>
    public Frame Frame { get; set; } = new();

    /// <summary>
    /// Temporarily switched off (Photoshop's shift-click), keeping the
    /// drawing. Null — and absent — while the mask applies, the ordinary case.
    /// </summary>
    public bool? Disabled { get; set; }

    /// <summary>Whether the mask currently applies. Derived; never serialized.</summary>
    [JsonIgnore] public bool Applies => Disabled != true;

    /// <summary>
    /// Painted coverage hides instead of shows. Null — and absent — until an
    /// artist inverts, so inverting is a flag rather than repainted strokes.
    /// </summary>
    public bool? Inverted { get; set; }

    /// <summary>Whether coverage hides rather than shows. Derived; never serialized.</summary>
    [JsonIgnore] public bool IsInverted => Inverted == true;

    /// <summary>A copy holding no reference in common with this one.</summary>
    /// <param name="frame">How the drawing is copied; see <see cref="Doc.Clone"/>.</param>
    public LayerMask Clone(Func<Frame, Frame>? frame = null)
    {
        var copy = (LayerMask)MemberwiseClone();
        copy.Frame = frame?.Invoke(Frame) ?? Frame.Clone();
        return copy;
    }
}

public sealed class Layer : IJsonOnDeserializing
{
    /// <summary>
    /// Keys a newer build wrote that this one does not know, carried through
    /// untouched so a save here does not drop them (Q230). Null unless a file
    /// supplied some; never edited, so a clone may share it.
    /// </summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Unknown { get; set; }

    public string Id { get; set; } = Ids.NewId("layer");

    public string Name { get; set; } = "Layer";

    public LayerKind Kind { get; set; } = LayerKind.Painted;

    public bool Visible { get; set; } = true;

    /// <summary>
    /// Blocks everything that changes pixels or geometry — paint, fill,
    /// transform, delete, blank, cel edits, and external writes. Visibility,
    /// opacity, blend mode and reordering stay available, so a locked layer
    /// is still useful as reference. A locked layer still renders and still
    /// exports: locking is about editing, not about hiding.
    /// </summary>
    public bool Locked { get; set; }

    /// <summary>
    /// Restrict painting to pixels that already have content, so colour can
    /// be changed without altering the silhouette. Recorded per stroke at
    /// paint time (see <see cref="Stroke.AlphaLocked"/>) rather than consulted
    /// at render time, or toggling it would repaint existing art.
    /// </summary>
    public bool AlphaLocked { get; set; }

    /// <summary>
    /// This layer is the document's paper. It holds the background colour as
    /// real, editable content rather than as a scene property, so unlocking
    /// it and painting on it works like any other layer — and erasing it
    /// genuinely reveals transparency instead of a colour the renderer keeps
    /// putting back.
    /// </summary>
    public bool IsBackground { get; set; }

    /// <summary>
    /// Overrides what the exporter would decide about this layer on its own.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Three states, and all three are needed. <c>true</c> leaves the layer out of
    /// every export whatever the mode says — the reference photo, the notes-to-self
    /// layer, the colour-check swatch. <c>false</c> keeps it in even when detection
    /// would drop it, which is the escape hatch for the case where the background
    /// <em>is</em> the asset: a backdrop, a sky, a tiling floor. <c>null</c>, the
    /// default, leaves it to <see cref="Export.BackgroundHandling"/>.
    /// </para>
    /// <para>
    /// Nullable rather than a <c>bool</c> so a document that never touches it writes
    /// no key — the camera's rule. A plain <c>bool</c> would put
    /// <c>"omitFromExport": false</c> on every layer of every document ever saved.
    /// </para>
    /// </remarks>
    public bool? OmitFromExport { get; set; }

    /// <summary>Whether the artist pinned this layer out of exports.</summary>
    [JsonIgnore] public bool IsOmittedFromExport => OmitFromExport == true;

    /// <summary>Whether the artist pinned this layer *into* exports.</summary>
    [JsonIgnore] public bool IsKeptInExport => OmitFromExport == false;

    /// <summary>
    /// Distance behind the picture plane, in document units — the multiplane
    /// depth of `docs/DESIGN-3d-space.md` stage 1. Null, and absent, on a
    /// layer that lives on the plane, which is every layer ever saved before
    /// this existed.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Depth without a camera does nothing.</b> Parallax is the
    /// depth-dependent response to camera moves (<see cref="LayerDepth"/>), so
    /// an asset document — which never has a camera — is untouched by
    /// construction, and no feature conflict is needed anywhere.
    /// </para>
    /// <para>
    /// Nullable rather than a <c>double</c> defaulting to zero, for
    /// <see cref="OmitFromExport"/>'s stated reason: a plain double would put
    /// <c>"depth": 0</c> on every layer of every document ever saved. Zero and
    /// null mean the same plane; authoring writes null for zero so the
    /// distinction can never leak into a file.
    /// </para>
    /// <para>
    /// Positive is away from the viewer (a far hill moves less); a small
    /// negative depth floats a layer in front of the plane and moves it more.
    /// <see cref="LayerDepth.Factor"/> clamps the useful range.
    /// </para>
    /// </remarks>
    public double? Depth { get; set; }

    /// <summary>Whether this layer sits off the picture plane. Derived; never serialized.</summary>
    [JsonIgnore] public bool HasDepth => Depth is not null && Depth.Value != 0;

    /// <summary>
    /// The painted alpha mask on this layer, or null — and absent — for every
    /// layer nobody has masked, which is every layer ever saved before this
    /// existed. See <see cref="LayerMask"/> for what a mask is made of and
    /// why it holds one drawing rather than cels.
    /// </summary>
    public LayerMask? Mask { get; set; }

    /// <summary>Whether an applying mask shapes this layer's output. Derived; never serialized.</summary>
    [JsonIgnore] public bool IsMasked => Mask is { } m && m.Applies;

    /// <summary>
    /// Composite this layer only where the layer below has content — the
    /// clipping mask. The base is the first layer beneath this one that is
    /// not itself clipped, so consecutive clipped layers share one base,
    /// Photoshop's rule. Null — and absent — on every unclipped layer, for
    /// <see cref="OmitFromExport"/>'s stated reason.
    /// </summary>
    /// <remarks>
    /// A flag rather than a base-layer id on purpose: the base is positional
    /// in Photoshop and positional here, so reordering does what an artist
    /// moving a clipped layer expects — it clips to whatever it now sits on —
    /// instead of silently dragging a reference to a layer it no longer
    /// touches. (The opposite trade from <see cref="BoneId"/>, where the
    /// *same* reasoning — what does the artist mean when they reorder? —
    /// picked the id.)
    /// </remarks>
    public bool? ClipToBelow { get; set; }

    /// <summary>Whether this layer clips to the one below. Derived; never serialized.</summary>
    [JsonIgnore] public bool IsClipped => ClipToBelow == true;

    /// <summary>
    /// Effects on this layer's own output, before blend — blur one layer,
    /// grade the ink — or null, and absent, on every layer nobody filtered
    /// (DESIGN-effects.md's first attachment).
    /// </summary>
    public Effects.EffectStack? Effects { get; set; }

    /// <summary>
    /// This layer is an adjustment layer: its <see cref="Effects"/> apply to
    /// the composite *beneath* it rather than to content of its own (Q151).
    /// Null — and absent — on every ordinary layer.
    /// </summary>
    /// <remarks>
    /// A nullable flag rather than a <see cref="LayerKind"/> member, so every
    /// document ever saved parses in every build that knows the enum — and
    /// because the layer machinery an adjustment wants is exactly the
    /// ordinary machinery: <see cref="Mask"/> carves where it applies,
    /// <see cref="ClipToBelow"/> scopes it to one layer's silhouette,
    /// <see cref="Opacity"/> is its strength, visibility switches it off. An
    /// adjustment layer's cels stay empty; nothing renders them.
    /// </remarks>
    public bool? Adjusts { get; set; }

    /// <summary>Whether this is an adjustment layer. Derived; never serialized.</summary>
    [JsonIgnore] public bool IsAdjustment => Adjusts == true;

    /// <summary>Whether any effect currently applies here. Derived; never serialized.</summary>
    [JsonIgnore] public bool HasLiveEffects => Effects is { } fx && fx.AppliesAnything;

    /// <summary>Whether this layer participates in onion-skin ghosting.</summary>
    /// <remarks>
    /// <b>Off for a new layer (owner, 2026-10-08).</b> The global switch says
    /// whether onion skin is on at all; this one picks the layers worth
    /// ghosting, and with every layer on by default a character's colour,
    /// shading and effects layers all ghosted at once. A layer read from a file
    /// starts on instead (<see cref="OnDeserializing"/>): files have written the
    /// key since it existed, so a saved layer keeps what it was, and one saved
    /// before it existed keeps the on it always had.
    /// </remarks>
    public bool OnionEnabled { get; set; }

    /// <summary>A layer from a file without the onion key was ghosted; it stays so.</summary>
    void IJsonOnDeserializing.OnDeserializing() => OnionEnabled = true;

    /// <summary>
    /// Pinned to the Timeline and the X-sheet (Q227): with the scene's
    /// <see cref="Scene.SheetPinnedOnly"/> on, this layer keeps its row. A view
    /// preference — it changes no pixel. True or null, never false, so it is
    /// absent unless used.
    /// </summary>
    public bool? SheetPinned { get; set; }

    public double Opacity { get; set; } = 1;

    /// <summary>
    /// Keys on this layer's opacity and transform (Q305), or null — and absent
    /// — on every layer nobody keyed. Read it through
    /// <see cref="LayerMotionOps.OpacityAt"/> and <see cref="LayerMotionOps.At"/>
    /// rather than <see cref="Opacity"/> wherever a frame is being drawn.
    /// </summary>
    public LayerMotion? Motion { get; set; }

    public LayerBlendMode BlendMode { get; set; } = LayerBlendMode.Normal;

    /// <summary>The layer folder this layer belongs to (null = ungrouped).</summary>
    public string? GroupId { get; set; }

    /// <summary>The link this layer is a member of (null = unlinked).</summary>
    public string? LinkId { get; set; }

    /// <summary>
    /// The bone every stroke on this layer follows unless it carries weights
    /// of its own — null, and absent, on a layer that is not rigged.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Named on the layer rather than inferred from adjacency</b> (Q90).
    /// Layer-above/below addressing was declined because reordering layers
    /// would silently retarget it, and a link that retargets when you drag
    /// something is the invisible-failure shape this area keeps producing.
    /// </para>
    /// <para>
    /// <b>The empty string means the whole skeleton</b>, auto-bound by
    /// distance, rather than one named bone — which is what a body wants where
    /// a cut-out limb wants a single bone. It is a value rather than a second
    /// nullable flag because "unrigged", "rigged to one bone" and "rigged to
    /// the skeleton" are three states of one question.
    /// </para>
    /// <para>
    /// Per-stroke <see cref="Stroke.Weights"/> still win wherever they exist:
    /// this is the layer's answer for lines nobody has painted weights on, and
    /// painting weights on one is how an artist overrides it.
    /// </para>
    /// </remarks>
    public string? BoneId { get; set; }

    /// <summary>Whether this layer follows the rig at all. Derived; never serialized.</summary>
    [JsonIgnore] public bool IsRigged => BoneId is not null;

    /// <summary>
    /// A layer that follows the whole skeleton is weighted by joint (Q217):
    /// rigid along each bone, blending only near where bones meet. True on
    /// a layer bound to the whole skeleton by a build that has joint
    /// weighting; null, and absent, on every layer bound before it — which
    /// keeps the inverse-square weighting it was authored with, because the
    /// owner chose that nothing already rigged poses differently.
    /// </summary>
    public bool? JointWeights { get; set; }

    /// <summary>Whether this layer follows the whole skeleton rather than one bone.</summary>
    [JsonIgnore] public bool FollowsWholeSkeleton => BoneId is { Length: 0 };

    /// <summary>One entry per timeline frame; a null Frame is a hold.</summary>
    /// <summary>
    /// The effects element that owns this layer, or null for every layer an
    /// artist made.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Q123: an element bakes into a layer of its own, so it can be hidden,
    /// blended and re-baked as a clean replace without touching anything else.
    /// Held here rather than matched by name, because renaming a layer is an
    /// ordinary thing to do and should not orphan the element — which would show
    /// up as the next bake quietly making a second layer.
    /// </para>
    /// <para>
    /// Provenance, never behaviour: the layer renders, exports and composites
    /// exactly as any other, and clearing this leaves an ordinary layer full of
    /// ordinary strokes. Absent from the file on every layer of every document
    /// that has never made an effect.
    /// </para>
    /// </remarks>
    public string? SimId { get; set; }

    public List<Cel> Cels { get; set; } = [];

    /// <summary>A copy holding no reference in common with this one.</summary>
    /// <param name="frame">How each drawing is copied; see <see cref="Doc.Clone"/>.</param>
    public Layer Clone(Func<Frame, Frame>? frame = null)
    {
        var copy = (Layer)MemberwiseClone();
        copy.Cels = Cels.Select(c => c.Clone(frame)).ToList();
        copy.Mask = Mask?.Clone(frame);
        copy.Effects = Effects?.Clone();
        copy.Motion = Motion?.Clone();
        return copy;
    }
}
