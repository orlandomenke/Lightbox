namespace Lightbox.App.Docking;

/// <summary>
/// Every panel the workspace can hold, named once so a layout can refer to
/// one without holding the control.
/// </summary>
/// <remarks>
/// These names are written into saved workspaces, so they are API: renaming a
/// member silently drops that panel out of every layout a user has saved.
/// </remarks>
public enum DockPanelId
{
    Project,
    Layers,
    Color,
    Sheets,
    Palette,
    Gradient,
    Reference,
    Symbols,
    Timeline,
    ToolOptions,
    Xsheet,
    GraphEditor,
    Channels,
    History,
    Navigator,
    Scene,
    Effects,
    GameClips,
    Motion,
}

/// <summary>Where a panel lives.</summary>
public enum DockSide
{
    Left,
    Right,
    Top,
    Bottom,
    Floating,
    /// <summary>Not on screen at all. Closing a panel parks it here.</summary>
    Hidden,
}

/// <summary>
/// What a panel needs from the space it is given, independent of where it
/// currently is.
/// </summary>
/// <param name="MaxExtent">
/// The widest a panel is ever worth making — across the strip, so width in a
/// side strip and height in a top or bottom one. Null means it grows with the
/// area, which is right for the three panels that hold a list as long as the
/// work: the timeline, the project tree and the layer stack. Everything else
/// is a fixed-size control with whitespace after it, and stretching those is
/// how a sidebar ends up half empty.
/// </param>
/// <param name="Movable">
/// False for the timeline. Its row is the length of the animation, so it is a
/// bottom-edge panel by construction; letting it be dragged into a 300px
/// sidebar offers a placement that cannot work.
/// </param>
public sealed record DockPanelInfo(
    DockPanelId Id,
    string Title,
    double? MaxExtent,
    double DefaultExtent,
    double MinExtent,
    bool Movable = true);

/// <summary>The catalogue. One entry per panel, and the only place sizes live.</summary>
public static class DockPanels
{
    public static readonly IReadOnlyList<DockPanelInfo> All =
    [
        new(DockPanelId.Project, "Project", MaxExtent: null, DefaultExtent: 200, MinExtent: 120),
        new(DockPanelId.Layers, "Layers", MaxExtent: null, DefaultExtent: 260, MinExtent: 120),
        new(DockPanelId.Color, "Color", MaxExtent: 320, DefaultExtent: 300, MinExtent: 140),
        new(DockPanelId.Sheets, "Reference sheets", MaxExtent: 320, DefaultExtent: 150, MinExtent: 80),
        new(DockPanelId.Palette, "Palette", MaxExtent: 320, DefaultExtent: 220, MinExtent: 110),
        new(DockPanelId.Gradient, "Gradient", MaxExtent: 320, DefaultExtent: 240, MinExtent: 120),
        new(DockPanelId.Reference, "Reference", MaxExtent: 320, DefaultExtent: 300, MinExtent: 140),
        // No cap: a grid of tiles has genuine use for width, the way the
        // project tree and the layer stack do.
        new(DockPanelId.Symbols, "Symbols", MaxExtent: null, DefaultExtent: 240, MinExtent: 130),
        new(DockPanelId.Timeline, "Timeline", MaxExtent: null, DefaultExtent: 280, MinExtent: 140, Movable: false),
        // The gear flyout grown up: brush parameters as a panel an artist can
        // keep open while tuning. No cap — the parameter pages use width the
        // way the layer stack does.
        new(DockPanelId.ToolOptions, "Tool options", MaxExtent: null, DefaultExtent: 300, MinExtent: 170),
        // The timeline family: the exposure sheet and the graph editor share
        // the bottom slot with the track timeline by default, as the
        // reference draws them — three views over one set of records.
        new(DockPanelId.Xsheet, "X-sheet", MaxExtent: null, DefaultExtent: 280, MinExtent: 140),
        new(DockPanelId.GraphEditor, "Graph editor", MaxExtent: null, DefaultExtent: 280, MinExtent: 140),
        new(DockPanelId.Channels, "Channels", MaxExtent: 320, DefaultExtent: 260, MinExtent: 140),
        // A list of labels: capped like the other list-of-rows loners that are
        // not as long as the work itself.
        new(DockPanelId.History, "Undo history", MaxExtent: 320, DefaultExtent: 240, MinExtent: 140),
        // A picture of the whole drawing with the view drawn on it. Capped and
        // short: it is glanced at and clicked, never read, and height spent on
        // it is height the layer stack wanted.
        new(DockPanelId.Navigator, "Navigator", MaxExtent: 320, DefaultExtent: 170, MinExtent: 110),
        // The multiplane authoring surface (Q84): depth rows and the camera's
        // path. In no default layout — shot machinery is absent until asked
        // for — so it exists only where an artist opened it.
        new(DockPanelId.Scene, "Scene", MaxExtent: 360, DefaultExtent: 240, MinExtent: 150),
        // Effects and adjustment layers (DESIGN-effects.md, Q151). Like the
        // Scene panel, in no default layout: a document that never filters
        // must never show effect UI — optional means absent.
        new(DockPanelId.Effects, "Effects", MaxExtent: 360, DefaultExtent: 260, MinExtent: 150),
        // A linked game's clips (Q300): a list, capped like History, though its
        // rows run two or three lines — clips are chosen once at the start of a
        // redraw, so the detail earns its height. The floor is what the header
        // bar needs: two 70 px text buttons, their gaps and the bar's padding,
        // with room left for the path. Absent from every default layout.
        new(DockPanelId.GameClips, "Game clips", MaxExtent: 360, DefaultExtent: 280, MinExtent: 200),
        // A layer's keyed opacity and transform at the playhead (Q305): six
        // field rows and a pivot. The floor is the key box, a 52 px label, an
        // "Ease in-out" box and a value field at its own minimum, with the
        // padding and a scrollbar (ui-critic: 220 left the ease a sliver).
        // Absent from every default layout.
        new(DockPanelId.Motion, "Motion", MaxExtent: 360, DefaultExtent: 280, MinExtent: 250),
    ];

    /// <summary>
    /// Panels that answer one question between them, and so default to sharing
    /// a slot as tabs. Reopening a closed member joins whichever of its kin is
    /// on screen (unless it was last grouped somewhere else by hand); the
    /// built-in layouts ship each family as one slot.
    /// </summary>
    private static readonly DockPanelId[][] Families =
    [
        [DockPanelId.Color, DockPanelId.Palette, DockPanelId.Gradient, DockPanelId.Channels],
        [DockPanelId.Timeline, DockPanelId.Xsheet, DockPanelId.GraphEditor],
        // What the work is made of and what it is made with (Q109): the tree of
        // documents, the reference for the subject, and the settings of the tool
        // in hand. Consulted one at a time and between strokes rather than
        // during one — which is the rule these groups follow, and the reason
        // Layers is not among them.
        [DockPanelId.Project, DockPanelId.Sheets, DockPanelId.ToolOptions],
    ];

    /// <summary>The panel's family-mates, itself excluded; empty for a loner.</summary>
    public static IReadOnlyList<DockPanelId> FamilyOf(DockPanelId id) =>
        Families.FirstOrDefault(f => f.Contains(id))?.Where(m => m != id).ToList()
        ?? (IReadOnlyList<DockPanelId>)[];

    public static DockPanelInfo Of(DockPanelId id) => All.First(p => p.Id == id);

    public static string TitleOf(DockPanelId id) => Of(id).Title;

    /// <summary>
    /// The widest a strip holding these panels is worth making, or null for no
    /// ceiling.
    /// </summary>
    /// <remarks>
    /// A strip is as wide as its widest panel wants, but no wider — except that
    /// a panel with no cap at all removes the ceiling, because it has genuine
    /// use for the space. This is what makes a sidebar a sidebar: sized for the
    /// controls in it, not for the largest thing that ever landed there.
    /// </remarks>
    public static double? CapOf(IEnumerable<DockPanelId> panels)
    {
        double cap = 0;
        var any = false;
        foreach (var id in panels)
        {
            any = true;
            if (Of(id).MaxExtent is not { } max) return null;
            cap = Math.Max(cap, max);
        }
        return any ? cap : null;
    }
}
