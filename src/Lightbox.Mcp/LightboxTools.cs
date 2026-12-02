using System.Buffers.Text;
using System.ComponentModel;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Lightbox.Mcp;

/// <summary>
/// The MCP tools Claude sees. Pure forwarding: every call goes over the pipe
/// to the running Lightbox app, which validates and applies it through the
/// same paths as in-app editing (so everything is undoable there).
///
/// Stroke JSON format (used by get_frame_strokes, insert_inbetweens,
/// draw_strokes): a stroke is
///   { "tool": "brush"|"eraser", "color": "#rrggbb", "size": number,
///     "hardness": 0..1, "opacity": 0..1, "label": string|null,
///     "points": [{ "x": number, "y": number, "pressure": 0..1 }, ...] }
/// Coordinates are scene pixels, origin top-left.
/// </summary>
[McpServerToolType]
public static class LightboxTools
{
    private static async Task<string> Text(string op, object? payload, CancellationToken ct)
    {
        var result = await PipeBridge.CallAsync(op, payload, ct);
        return result.ValueKind == JsonValueKind.Undefined ? "{}" : result.GetRawText();
    }

    [McpServerTool(Name = "import_character"), Description(
        "Import a character from an asset-library project into the open project: " +
        "its animations, its palette and its variants. Importing copies rather " +
        "than links. Importing the same character again merges: copies that came " +
        "from the library take its newer version, animations the library gained " +
        "are added, and documents made locally are never touched. Copies the " +
        "artist has edited since import are KEPT and reported under keptEdited " +
        "unless replaceEdited is true — replacing discards the artist's edits, " +
        "so pass it only when that is explicitly wanted. \"library\" is a path " +
        "to a library project or a folder holding several; omit it to search " +
        "the library folders the artist has configured.")]
    public static Task<string> ImportCharacter(
        string character, string? library = null, bool replaceEdited = false,
        CancellationToken ct = default)
        => Text("import_character", new { library, character, replaceEdited }, ct);

    [McpServerTool(Name = "get_scene"), Description(
        "Get the Lightbox scene: canvas size, fps, frame count, current frame, " +
        "and the layers (id, name, kind, visibility, which frames are keyed, the folderId it is in, " +
        "and the carve/effect state: hasMask, clipped, keptInsideOf (the folder-shape layer carving it), isAdjustment, " +
        "hasEffects — render_frame already shows all of them applied), and, " +
        "when there are any, the folders topmost first (id, name, parentId, " +
        "visible, locked, empty, and shapeLayerId plus shapeHidden when the folder keeps its layers inside one). " +
        "Call this first to orient yourself. It also reports which builds you " +
        "are talking to: appBuild is the running Lightbox, mcpBuild is this " +
        "server. If they disagree, or mcpBuild is missing entirely, this server " +
        "is an older published copy than the application — republish it and " +
        "restart the MCP client before trusting a bug to be fixed.")]
    public static async Task<string> GetScene(CancellationToken ct)
    {
        var result = await PipeBridge.CallAsync("get_scene", null, ct);
        return WithBuild(result);
    }

    /// <summary>
    /// Add this server's own build to a payload the app produced.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The app supplies <c>appBuild</c> and this adds <c>mcpBuild</c>, which
    /// makes the pair say something neither could alone. The asymmetry is
    /// deliberate and is the whole design: a server too old to have this method
    /// still forwards the app's key verbatim, so <b>a missing <c>mcpBuild</c> is
    /// itself the answer</b> — that server predates the stamp and is certainly
    /// stale. A version that can only report itself when it is new enough to
    /// report anything would be useless for exactly the case it exists for.
    /// </para>
    /// <para>
    /// Failure here is silent by design. A payload that is not an object, or a
    /// shape that changes later, must not cost the caller the scene it asked
    /// for — a diagnostic that can break the tool it annotates is a worse bug
    /// than the one it was added to diagnose.
    /// </para>
    /// </remarks>
    private static string WithBuild(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object) return Raw(payload);
        try
        {
            var node = JsonNode.Parse(payload.GetRawText())?.AsObject();
            if (node is null) return Raw(payload);
            node["mcpBuild"] = BuildInfo.Build;
            return node.ToJsonString();
        }
        catch (JsonException)
        {
            return Raw(payload);
        }
    }

    private static string Raw(JsonElement payload) =>
        payload.ValueKind == JsonValueKind.Undefined ? "{}" : payload.GetRawText();

    /// <summary>Test seam: <see cref="WithBuild"/> without a running app on the pipe.</summary>
    internal static string WithBuildForTests(JsonElement payload) => WithBuild(payload);

    /// <summary>
    /// Test seam: the blocks <see cref="RenderFrame"/> would return for a
    /// payload the app really produced, without a running app on the pipe.
    /// </summary>
    internal static IEnumerable<ContentBlock> RenderFrame_ForTests(JsonElement payload) =>
        ReductionNote(payload) is { } note ? [note, ImageBlock(payload)] : [ImageBlock(payload)];

    [McpServerTool(Name = "list_frame_strokes"), Description(
        "List what a drawing contains without its geometry: one line per stroke " +
        "with index, label, colour, pointCount and box [x,y,w,h]. About a " +
        "twelfth the size of get_frame_strokes — read this first, then fetch " +
        "geometry only for the strokes you will actually change. A box says " +
        "where a stroke is, never what it does: a straight line and a curve " +
        "between the same endpoints list almost identically, and strokes an " +
        "artist drew carry no label at all. Fetch the geometry before treating " +
        "a stroke as one you can carry over unchanged.")]
    public static Task<string> ListFrameStrokes(
        [Description("Timeline frame index, 0-based")] int frameIndex,
        CancellationToken ct,
        [Description("Layer id from get_scene; omit for the active layer")] string? layerId = null) =>
        Text("list_frame_strokes", new { frameIndex, layerId }, ct);

    [McpServerTool(Name = "get_frame_strokes"), Description(
        "Get stroke geometry from the drawing exposed at a timeline frame (JSON, " +
        "same stroke format used for drawing). Returns every stroke unless you " +
        "pass labels or indices, which fetch just those (indices are the ones " +
        "list_frame_strokes reports). A whole dense frame can run to tens of " +
        "thousands of tokens, so prefer naming what you need. Also returns " +
        "keyIndex — the frame the drawing is actually keyed on.")]
    public static Task<string> GetFrameStrokes(
        [Description("Timeline frame index, 0-based")] int frameIndex,
        CancellationToken ct,
        [Description("Layer id from get_scene; omit for the active layer, required with labels/indices")] string? layerId = null,
        [Description("Stroke labels to fetch; omit for all")] string[]? labels = null,
        [Description("Stroke indices from list_frame_strokes; omit for all")] int[]? indices = null) =>
        Text("get_frame_strokes", new { frameIndex, layerId, labels, indices }, ct);

    [McpServerTool(Name = "render_frame"), Description(
        "Render a timeline frame to an image so you can SEE the drawing. " +
        "Use this to inspect keyframes before inbetweening and to check your " +
        "own results after inserting frames. Capped at 768px on the long edge: " +
        "enough for pose, timing and staging, and NOT enough for fine marks — " +
        "eyebrows, eyes and small hands thin out or vanish at the cap, more so " +
        "the larger the canvas. Pass longEdge 0 for the authored size whenever " +
        "you are judging detail that small, or a smaller number for a cheap look.")]
    public static async Task<IEnumerable<ContentBlock>> RenderFrame(
        [Description("Timeline frame index, 0-based")] int frameIndex,
        CancellationToken ct,
        [Description("Long-edge cap in px; omit for 768, 0 for authored size")] int? longEdge = null)
    {
        var result = await PipeBridge.CallAsync("render_frame", new { frameIndex, longEdge }, ct);
        var image = ImageBlock(result);
        return ReductionNote(result) is { } note ? [note, image] : [image];
    }

    /// <summary>
    /// A line saying the picture is smaller than the canvas, when it is.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Absent at full size, on purpose.</b> Saying "1.00×" on every
    /// unreduced render is the noise this surface is trying to remove, and it
    /// would train a reader to skip the line in the one case it matters.
    /// </para>
    /// <para>
    /// It exists because G12's art-director measured what the cap costs and the
    /// answer was not "a bit softer": at 768 a 1080p frame keeps its pose and
    /// loses 84% of the fine dark pixels on a face, and a 4K frame loses
    /// eyebrows and eyes entirely. The cap survives that finding because it is
    /// right for what the tool is mostly for — pose, timing, staging. What did
    /// not survive is the reduction being <em>silent</em>: an agent checking its
    /// own inbetween would see a browless head whether it had drawn one or not,
    /// and would have no way to know it was looking at a fifth of the picture.
    /// </para>
    /// </remarks>
    private static TextContentBlock? ReductionNote(JsonElement result)
    {
        if (result.ValueKind != JsonValueKind.Object
            || !result.TryGetProperty("scale", out var s)
            || s.GetDouble() >= 1.0)
        {
            return null;
        }
        static int Int(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) ? v.GetInt32() : 0;
        return new TextContentBlock
        {
            Text = $"Shown at {Int(result, "width")}×{Int(result, "height")}, "
                   + $"{s.GetDouble():0.##}× of the {Int(result, "sceneWidth")}×{Int(result, "sceneHeight")} canvas. "
                   + "Pose, timing and staging are reliable at this size; fine marks — eyebrows, eyes, "
                   + "small hands — are thinned or gone. Re-render with longEdge 0 before judging those.",
        };
    }

    [McpServerTool(Name = "insert_inbetweens"), Description(
        "Insert inbetween frames between keyframe aIndex and the next keyframe. " +
        "framesJson is a JSON array like " +
        "[{\"t\":0.5,\"strokes\":[...stroke objects...]}], with 0<t<1 being the " +
        "position between key A (t=0) and key B (t=1). Draw each inbetween as " +
        "a full drawing in the stroke format; preserve stroke labels across " +
        "frames; follow arcs, not straight lines. The insertion is one undo " +
        "step in Lightbox.")]
    public static async Task<string> InsertInbetweens(
        [Description("Frame index of keyframe A (must be keyed)")] int aIndex,
        [Description("JSON array of {t, strokes[]} inbetween frames")] string framesJson,
        CancellationToken ct,
        [Description("Layer id from get_scene; omit for the active layer")] string? layerId = null)
    {
        var frames = ParseJsonArg(framesJson, "framesJson");
        return await Text("insert_inbetweens", new { aIndex, layerId, frames }, ct);
    }

    [McpServerTool(Name = "draw_strokes"), Description(
        "Append strokes to the drawing exposed at a timeline frame. " +
        "strokesJson is a JSON array of stroke objects (see stroke format). " +
        "Give each stroke a short semantic label (e.g. \"head-outline\") so " +
        "drawings can be inbetweened later. One undo step in Lightbox.")]
    public static async Task<string> DrawStrokes(
        [Description("Timeline frame index, 0-based")] int frameIndex,
        [Description("JSON array of stroke objects")] string strokesJson,
        CancellationToken ct,
        [Description("Layer id from get_scene; omit for the active layer")] string? layerId = null)
    {
        var strokes = ParseJsonArg(strokesJson, "strokesJson");
        return await Text("draw_strokes", new { frameIndex, layerId, strokes }, ct);
    }

    [McpServerTool(Name = "clean_lines"), Description(
        "Tidy the lines of the drawing exposed at a frame without redrawing it: " +
        "wobble and kinks smoothed, overshoots trimmed, small gaps closed where " +
        "lines meet, specks and faint orphan marks removed. Smoothing and " +
        "joins move no point further than its line is wide; a trim cuts only " +
        "a short overshoot; strokes are never merged or added. " +
        "mode \"keys\" (default) cleans toward the key or breakdown either side " +
        "— use it on generated inbetweens; \"frame\" cleans the drawing on its " +
        "own at a strength. By default the cleanup is only previewed on the " +
        "artist's canvas, with Apply and Cancel, and the reply says what it " +
        "would change (counts per kind, and up to 50 strokes one by one); " +
        "apply:true writes it as one undo step. Keys and breakdowns are " +
        "refused unless includeKeys:true, and even then only previewed — the " +
        "artist applies those. Refused while the artist has a preview open. " +
        "Deterministic.")]
    public static Task<string> CleanLines(
        [Description("Timeline frame index, 0-based")] int frameIndex,
        CancellationToken ct,
        [Description("keys (default) or frame")] string? mode = null,
        [Description("light, medium (default) or strong; frame mode only")] string? strength = null,
        [Description("Write the cleanup as one undo step instead of previewing it")] bool apply = false,
        [Description("Allow previewing a cleanup of a key or breakdown, which are the artist's own drawings")] bool includeKeys = false,
        [Description("Layer id from get_scene; omit for the active layer")] string? layerId = null) =>
        Text("clean_lines", new { frameIndex, layerId, mode, strength, apply, includeKeys }, ct);

    [McpServerTool(Name = "render_line_review"), Description(
        "Read an inbetween for mistakes the inbetweener made: returns a picture of key A, the inbetween " +
        "and key B side by side with every line labelled (A1…, L1…, B1…), a listing that says at each end " +
        "of each line which lines are near, how far, and how far they run alongside, and a sheet token for " +
        "fix_lines. THE KEYS DECIDE what is a mistake: a feature is one only when neither key has it at the " +
        "matching place (two lines running on past a joint side by side where both keys meet them at one " +
        "point; an end that stops short where both keys join; a leftover mark neither key has). Anything both " +
        "keys share is the artist's style. Inbetweens only.")]
    public static async Task<IEnumerable<ContentBlock>> RenderLineReview(
        [Description("Timeline frame index of the inbetween, 0-based")] int frameIndex,
        CancellationToken ct,
        [Description("Layer id from get_scene; omit for the active layer")] string? layerId = null)
    {
        var result = await PipeBridge.CallAsync("render_line_review", new { frameIndex, layerId }, ct);
        var sheet = result.TryGetProperty("sheet", out var t) ? t.GetString() : null;
        var listing = result.TryGetProperty("listing", out var l) ? l.GetString() : null;
        return
        [
            new TextContentBlock { Text = $"sheet: {sheet}\n\n{listing}" },
            ImageBlock(result),
        ];
    }

    [McpServerTool(Name = "fix_lines"), Description(
        "Name fixes for the mistakes you found with render_line_review; the engine makes them and they " +
        "appear as a preview on the artist's canvas with Apply and Cancel. fixesJson is a JSON array of " +
        "{kind:\"trim\"|\"join\"|\"remove\", line, end:\"start\"|\"end\", other (line number or null), " +
        "otherEnd:\"start\"|\"end\", cites:[\"A3\",\"B5\"…], reason}. trim cuts line's end back to where it " +
        "meets other (at most half the line); join carries two ends onto one point (at most 40 px apart); " +
        "remove takes out a short mark. Every fix must cite the key lines it was judged against or it is " +
        "refused. Pass the sheet token render_line_review gave; if the drawing changed since, read it again. " +
        "apply:true writes the fixes as one undo step instead of previewing them. Refused while the artist " +
        "has a preview open.")]
    public static Task<string> FixLines(
        [Description("Timeline frame index of the inbetween, 0-based")] int frameIndex,
        [Description("The sheet token from render_line_review")] string sheet,
        [Description("JSON array of fixes")] string fixesJson,
        CancellationToken ct,
        [Description("Write the fixes as one undo step instead of previewing them")] bool apply = false,
        [Description("Layer id from get_scene; omit for the active layer")] string? layerId = null)
    {
        var fixes = ParseJsonArg(fixesJson, "fixesJson");
        return Text("fix_lines", new { frameIndex, layerId, sheet, fixes, apply }, ct);
    }

    [McpServerTool(Name = "set_key"), Description(
        "Make a timeline frame a key DRAWING on a layer (the exposure sheet; " +
        "to animate opacity or position use set_layer_motion_key), creating an empty drawing if " +
        "that frame is currently a hold, or re-marking the role of the drawing " +
        "already there. Roles are key, breakdown or inbetween. A frameIndex " +
        "past the end of the timeline extends it. Use this to lay out an " +
        "exposure sheet before drawing into it; draw_strokes then fills a key " +
        "in. Returns created:true when the drawing is new. One undo step.")]
    public static Task<string> SetKey(
        [Description("Timeline frame index, 0-based")] int frameIndex,
        CancellationToken ct,
        [Description("key (default), breakdown or inbetween")] string? role = null,
        [Description("Layer id from get_scene; omit for the active layer")] string? layerId = null) =>
        Text("set_key", new { frameIndex, role, layerId }, ct);

    [McpServerTool(Name = "set_layer_motion_key"), Description(
        "Animate a layer's opacity or transform: key ONE channel on a frame. " +
        "This never creates or changes a drawing — to mark a drawing on the " +
        "exposure sheet use set_key. Channels and units: opacity 0-1 (outside " +
        "is clamped; the reply gives the stored value); x and y an offset in " +
        "canvas pixels from where the layer is drawn, +x right, +y down; " +
        "rotation in degrees, clockwise, unbounded (720 = two turns, values " +
        "interpolate as numbers, so 350 to 10 turns back 340 degrees — key 370 " +
        "for the short way); scaleX/scaleY a factor (1 = at rest, negative " +
        "mirrors, 0 is refused). Rotation and scale turn about the layer's " +
        "pivot; the first rotation or scale key places it on the centre of the " +
        "drawing at that frame unless set_layer_pivot already did. Channels key " +
        "independently. Before the first key and after the last a channel holds " +
        "its value. ease is how this key eases into the next: linear, easeIn, " +
        "easeOut, easeInOut or hold (keep this value until the next key, then " +
        "jump); the last key's ease has no effect. Default: linear for " +
        "opacity, easeInOut otherwise. Frames past the end of the timeline are " +
        "allowed and kept. One undo step per call.")]
    public static Task<string> SetLayerMotionKey(
        [Description("Timeline frame index, 0-based")] int frameIndex,
        [Description("opacity, x, y, rotation, scaleX or scaleY")] string channel,
        [Description("The value at that frame, in the channel's units")] double value,
        CancellationToken ct,
        [Description("linear, easeIn, easeOut, easeInOut or hold")] string? ease = null,
        [Description("Layer id from get_scene; omit for the active layer")] string? layerId = null) =>
        Text("set_layer_motion_key", new { frameIndex, channel, value, ease, layerId }, ct);

    [McpServerTool(Name = "clear_layer_motion_key"), Description(
        "Remove a layer's opacity/transform key on a frame — one channel, or " +
        "every channel when channel is omitted. Refused, with the reason, when " +
        "there is no such key. Clearing a channel's last key returns it to rest " +
        "(x/y 0, rotation 0, scale 1); for opacity the layer keeps the cleared " +
        "key's value as its plain opacity. One undo step per call.")]
    public static Task<string> ClearLayerMotionKey(
        [Description("Timeline frame index, 0-based")] int frameIndex,
        CancellationToken ct,
        [Description("opacity, x, y, rotation, scaleX or scaleY; omit for all")] string? channel = null,
        [Description("Layer id from get_scene; omit for the active layer")] string? layerId = null) =>
        Text("clear_layer_motion_key", new { frameIndex, channel, layerId }, ct);

    [McpServerTool(Name = "set_layer_pivot"), Description(
        "Place the point a layer turns and scales about, in canvas pixels from " +
        "the top-left, y down. Not keyed: one pivot per layer. On a frame where " +
        "the layer is turned or scaled, moving the pivot moves the picture; " +
        "where it is at rest, nothing moves. Until placed (here, or by the first " +
        "rotation or scale key) it is null. One undo step.")]
    public static Task<string> SetLayerPivot(
        [Description("Pivot x, canvas pixels")] double x,
        [Description("Pivot y, canvas pixels")] double y,
        CancellationToken ct,
        [Description("Layer id from get_scene; omit for the active layer")] string? layerId = null) =>
        Text("set_layer_pivot", new { x, y, layerId }, ct);

    [McpServerTool(Name = "get_layer_motion"), Description(
        "Read a layer's opacity/transform keys: channels lists only the keyed " +
        "channels, each with its keys (frame, value, ease); at gives every " +
        "channel's value at frameIndex, keyed or not (opacity 0-1, x/y and " +
        "pivot in canvas pixels, rotation in degrees, scale a factor). " +
        "keyed:false means the layer is drawn where it was drawn on every " +
        "frame. get_scene marks keyed layers with hasMotion.")]
    public static Task<string> GetLayerMotion(
        CancellationToken ct,
        [Description("Frame to evaluate at, 0-based (default 0)")] int frameIndex = 0,
        [Description("Layer id from get_scene; omit for the active layer")] string? layerId = null) =>
        Text("get_layer_motion", new { frameIndex, layerId }, ct);

    [McpServerTool(Name = "extend_exposure"), Description(
        "Hold the drawing exposed at a frame one frame longer, on this layer " +
        "only — the rest of the layer shifts right, other layers are untouched " +
        "(classic X-sheet behaviour). Use it to lengthen a single hold; use " +
        "set_exposure_step to re-time a whole range at once. One undo step.")]
    public static Task<string> ExtendExposure(
        [Description("Timeline frame index, 0-based")] int frameIndex,
        CancellationToken ct,
        [Description("Layer id from get_scene; omit for the active layer")] string? layerId = null) =>
        Text("extend_exposure", new { frameIndex, layerId }, ct);

    [McpServerTool(Name = "reduce_exposure"), Description(
        "Shorten the exposure at a frame by one, removing the hold directly " +
        "after it and pulling the layer left. A drawing is never removed, so " +
        "this fails rather than doing nothing when the next frame is itself a " +
        "key. One undo step.")]
    public static Task<string> ReduceExposure(
        [Description("Timeline frame index, 0-based")] int frameIndex,
        CancellationToken ct,
        [Description("Layer id from get_scene; omit for the active layer")] string? layerId = null) =>
        Text("reduce_exposure", new { frameIndex, layerId }, ct);

    [McpServerTool(Name = "set_exposure_step"), Description(
        "Re-time a range of frames so every drawing in it is held for `step` " +
        "frames — step 2 is what an animator means by \"animating on 2s\". The " +
        "range gets longer and no drawing is lost; holds already inside it are " +
        "absorbed rather than multiplied, so applying step 2 twice stays on 2s " +
        "rather than landing on 4s. Returns the frames the range grew by. One " +
        "undo step.")]
    public static Task<string> SetExposureStep(
        [Description("First frame of the range, 0-based")] int from,
        [Description("Last frame of the range, 0-based")] int to,
        [Description("Frames to hold each drawing for; 2 = on 2s")] int step,
        CancellationToken ct,
        [Description("Layer id from get_scene; omit for the active layer")] string? layerId = null) =>
        Text("set_exposure_step", new { from, to, step, layerId }, ct);

    [McpServerTool(Name = "create_folder"), Description(
        "Make an empty layer folder: at the top of the stack, or at the top inside " +
        "another folder (inFolderId, from get_scene's folders). A folder groups layers " +
        "and other folders; hiding or locking it hides or locks everything inside. " +
        "Returns folderId. Refused inside a locked folder. One undo step.")]
    public static Task<string> CreateFolder(
        CancellationToken ct,
        [Description("Folder name; omit for the next free \"Folder n\"")] string? name = null,
        [Description("Folder id to create it inside; omit for the top level")] string? inFolderId = null) =>
        Text("create_folder", new { name, inFolderId }, ct);

    [McpServerTool(Name = "move_to_folder"), Description(
        "Put a layer or a folder (with everything in it) at the TOP inside the folder " +
        "folderId. folderId is REQUIRED to file into a folder; OMITTING it takes the " +
        "item OUT of every folder instead, to sit just above the folder it was in. " +
        "Landing at a folder's top can pass other layers, which changes the stacking " +
        "and so the picture on every frame: such a move is refused, naming the layers " +
        "it would pass, unless reorder is true. Also refused for a locked layer or " +
        "folder, into a locked folder, a folder into itself, or nesting deeper than " +
        "32. Returns the folderId it ended up in and reordered (whether the stacking " +
        "changed). One undo step.")]
    public static Task<string> MoveToFolder(
        [Description("Layer or folder id from get_scene")] string id,
        CancellationToken ct,
        [Description("Destination folder id. Omit ONLY to move the item out of every folder")] string? folderId = null,
        [Description("Allow a move that changes the stacking (and so the picture); default false")] bool reorder = false) =>
        Text("move_to_folder", new { id, folderId, reorder }, ct);

    [McpServerTool(Name = "group_layers"), Description(
        "Put layers and folders into a new folder where the topmost of them is. " +
        "Items that are next to each other in the stack group without changing " +
        "anything you can see. Items with other layers between them have to be " +
        "gathered into one run, which changes the stacking and so the picture: " +
        "that is refused, naming the layers in between, unless reorder is true. " +
        "Refused for a locked item. Returns folderId and reordered. One undo step.")]
    public static Task<string> GroupLayers(
        [Description("Layer and folder ids from get_scene")] string[] ids,
        CancellationToken ct,
        [Description("Folder name; omit for the next free \"Folder n\"")] string? name = null,
        [Description("Allow gathering items that are apart (changes the picture); default false")] bool reorder = false) =>
        Text("group_layers", new { ids, name, reorder }, ct);

    [McpServerTool(Name = "set_folder_shape"), Description(
        "Make a layer its folder's shape: every layer ABOVE it in the same folder (higher " +
        "in the stack, drawn later) then shows only where it or the layers UNDER it in that " +
        "folder have content, so shading and highlights stay inside the flat colours. The " +
        "shape layer and everything under it are not carved. One shape per folder; setting " +
        "a new one replaces the old. If every layer of the shape is hidden, the layers above " +
        "show nothing (get_scene's shapeHidden). The strokes are never cut: keepInside=false " +
        "on the shape layer releases the folder and shows them all again; moving the shape " +
        "layer out of the folder or deleting it releases it too. Refused for a layer in no " +
        "folder, a locked layer or folder, or keepInside=false on a layer that is not the " +
        "shape. Returns folderId, shapeLayerId (absent once released) and changed. One undo step.")]
    public static Task<string> SetFolderShape(
        [Description("Layer id from get_scene; it must be inside a folder")] string layerId,
        CancellationToken ct,
        [Description("true to keep the layers above inside it (default), false to release the folder")] bool keepInside = true) =>
        Text("set_folder_shape", new { layerId, keepInside }, ct);

    [McpServerTool(Name = "render_match_pieces"), Description(
        "See the two keys of an inbetween gap with every line numbered, to say which " +
        "line of key A becomes which line of key B. frameIndex is any frame from key " +
        "A up to (not including) key B; key A is the key or breakdown at or before it, " +
        "key B the next one. Strokes are cut where another line ends against them and " +
        "at sharp corners, exactly as Lightbox's Match lines mode cuts them, and each " +
        "piece is labelled A1, A2... on the left panel and B1, B2... on the right. Both " +
        "panels share one crop, so a line that did not move is in the same place in " +
        "both; the other key is drawn faintly underneath. Pieces already matched share " +
        "a colour across the panels. The text block lists each piece's box [x,y,w,h] " +
        "and length in scene pixels, the gap's existing matches, and the cut token " +
        "set_line_matches needs; each existing match says by artist or agent. Read the picture as an animator would: the same part " +
        "of the subject (thigh, shin, heel, cuff) in its new pose, not the nearest line.")]
    public static async Task<IEnumerable<ContentBlock>> RenderMatchPieces(
        [Description("Any frame of the gap, 0-based")] int frameIndex,
        CancellationToken ct,
        [Description("Layer id from get_scene; omit for the active layer")] string? layerId = null,
        [Description("Long edge of one panel in px; omit for 640, at most 778")] int? longEdge = null)
    {
        var result = await PipeBridge.CallAsync("render_match_pieces", new { frameIndex, layerId, longEdge }, ct);
        return [new TextContentBlock { Text = WithoutImage(result) }, ImageBlock(result)];
    }

    /// <summary>The payload as text with its image taken out, which travels as its own block.</summary>
    internal static string WithoutImage(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object) return Raw(payload);
        var node = JsonNode.Parse(payload.GetRawText())!.AsObject();
        node.Remove("pngBase64");
        return node.ToJsonString();
    }

    [McpServerTool(Name = "set_line_matches"), Description(
        "Say which lines of key A are which lines of key B in a gap, using the piece " +
        "names from render_match_pieces. matchesJson is a JSON array like " +
        "[{\"a\":[\"A1\"],\"b\":[\"B3\"]},{\"a\":[\"A2\",\"A3\"],\"b\":[\"B1\"],\"solid\":true}]: " +
        "a line may become several, several may become one. Give the direction-free " +
        "correspondence only; Lightbox works out order and direction. solid:true marks " +
        "a part that moves as one rigid object (a shoe, a cuff), solid:false lines that " +
        "bend; omit it to let Lightbox decide. Leave a piece out of every match when it " +
        "appears or disappears between the keys. Pass the cut token you were given; a " +
        "key changed since is refused. Your matches are saved as suggestions and replace " +
        "your earlier suggestions on this gap; matches the artist made (by:\"artist\" in " +
        "render_match_pieces) are kept, and naming one of their pieces is refused. Saved as " +
        "one undo step; the gap's inbetweens Lightbox drew and nobody changed are redrawn " +
        "from the matches, and the artist accepts or corrects them in the Match lines mode. " +
        "Prefer matches that pair similar amounts of line: many pieces onto one long line, " +
        "or a whole shoe onto a few marks, draws badly.")]
    public static async Task<string> SetLineMatches(
        [Description("Any frame of the gap, 0-based")] int frameIndex,
        [Description("cut from render_match_pieces")] string cut,
        [Description("JSON array of {a:[names], b:[names], solid?}")] string matchesJson,
        CancellationToken ct,
        [Description("Layer id from get_scene; omit for the active layer")] string? layerId = null)
    {
        var matches = ParseJsonArg(matchesJson, "matchesJson");
        return await Text("set_line_matches", new { frameIndex, layerId, cut, matches }, ct);
    }

    [McpServerTool(Name = "list_reference_views"), Description(
        "List the document's character sheets and their views (id, name, size). " +
        "Character sheets are reference art of the subject (front/side/…) that " +
        "lives outside the timeline — the authoritative design to keep frames " +
        "on-model and to draw parts of the subject that motion reveals.")]
    public static Task<string> ListReferenceViews(CancellationToken ct) =>
        Text("list_reference_views", null, ct);

    [McpServerTool(Name = "render_reference_view"), Description(
        "Render one character-sheet view to an image so you can SEE the " +
        "subject's design. Use it before drawing or inbetweening a character " +
        "so your strokes stay on-model.")]
    public static async Task<ImageContentBlock> RenderReferenceView(
        [Description("View id from list_reference_views")] string viewId,
        CancellationToken ct)
    {
        var result = await PipeBridge.CallAsync("render_reference_view", new { viewId }, ct);
        return ImageBlock(result);
    }

    // ---- the Unity link (docs/DESIGN-unity-link.md) ---------------------------------

    [McpServerTool(Name = "list_game_clips"), Description(
        "List the sprite animation clips of the Unity game linked to this project: each clip's path " +
        "inside the game (pass it to open_game_clip exactly as given), name, folder, length in frames, " +
        "frame rate, and the other clips that show some of the same sprites. The artist links the game " +
        "in the Game clips docker; no tool can choose a folder, and with no link this says so.")]
    public static Task<string> ListGameClips(CancellationToken ct) =>
        Text("list_game_clips", null, ct);

    [McpServerTool(Name = "open_game_clip"), Description(
        "Open one clip of the linked Unity game in a new document to redraw, and make it the one being " +
        "worked on (nothing else is closed). Each sprite the clip shows becomes a drawing on the Drawing " +
        "layer at its exposure, on a canvas lined up by the sprites' pivots, over the game's picture on a " +
        "locked Placeholder layer that is never exported. Good work: draw on the Drawing layer (or new " +
        "layers), on-model with the game's picture, inside each sprite's cell (ink past it blocks the " +
        "write), feet and pivot where the placeholder has them; a frame left empty keeps the game's " +
        "picture. A sprite other clips also show changes them too. Only clips list_game_clips returns open.")]
    public static Task<string> OpenGameClip(
        [Description("The clip's path inside the game, exactly as list_game_clips gives it, e.g. Assets/Hero/Run.anim")] string clip,
        CancellationToken ct) =>
        Text("open_game_clip", new { clip }, ct);

    [McpServerTool(Name = "preview_write_back"), Description(
        "Needs a clip opened with open_game_clip. Checks what writing the current document back into " +
        "its Unity game would do, writing nothing. Per sprite: status, frames (0-based timeline indices, " +
        "as get_frame_strokes takes) and why. ready = would be written; notDrawn = still to draw, keeps " +
        "the game's picture; skipped = cannot be written exactly and is left alone; blocking the whole " +
        "write: stale (changed in Unity since it was opened), conflict (one sprite shown on several frames " +
        "with different drawings), overflow (ink past the cell, sizes in inkPastCell). sharedWith names " +
        "other clips a ready sprite also changes: tell the artist before they write. laidOnBackground names " +
        "sheets with no real transparency (colour read off the sheet's corners): the redraw is laid on that " +
        "colour, so its empty parts and soft edges become it. That is what the game shows; tell the artist, " +
        "do not treat it as a fault. staysRgb = an RGB file, written back RGB. " +
        "new = a clip the artist started with New game clip has no sprite for this drawing yet: writing " +
        "grows the sheet and adds one under the name given (nothing already in the sheet moves); its " +
        "picture row has an empty game cell. Tell the artist which frames become new sprites. " +
        "The picture has one " +
        "row per drawn or blocking sprite, blocking rows first, as listed in pictured: the game's cell " +
        "left, the redraw right, the pivot marked, small cells enlarged by whole pixels; up to 11 rows. " +
        "Only the artist writes, with File > Write back to game.")]
    public static async Task<IEnumerable<ContentBlock>> PreviewWriteBack(
        CancellationToken ct,
        [Description("Leave false unless the artist asked for cut-off ink: true turns ink past a cell from a blocking problem into silent cropping (reported as inkWillBeCut).")] bool clipOverflow = false)
    {
        var result = await PipeBridge.CallAsync("preview_write_back", new { clipOverflow }, ct);
        var hasImage = result.ValueKind == JsonValueKind.Object
                       && result.TryGetProperty("pngBase64", out var png) && png.ValueKind == JsonValueKind.String;
        return hasImage ? [new TextContentBlock { Text = ReportWithoutImage(result) }, ImageBlock(result)]
                        : [new TextContentBlock { Text = result.GetRawText() }];
    }

    [McpServerTool(Name = "preview_game_sheet_slicing"), Description(
        "Shows how Lightbox would cut one PNG sprite sheet of the linked Unity game into sprites; writes nothing. " +
        "Lightbox has already searched many settings and checked its own cut (checks: no overlapping rects, " +
        "almost no drawing left uncut, one figure per rect, rects trimmed to ink, each row's pivots on the ground " +
        "most of it stands on, or centred for a row of effects). If canWrite is false, tell the artist why " +
        "(refused, the failed checks) and do not call again for the same sheet: retrying cannot help, the sheet " +
        "needs the artist's eye. If canWrite is true, tell the artist to look at the picture and write it with " +
        "File > Slice game sheet; report removedCount first if present (a clip showing a removed sprite loses " +
        "that frame) and never say anything was written. A cell covering a sprite the sheet already has keeps " +
        "that sprite's name and id (keptCount), so clips keep showing the same figure. rows lists sprites per " +
        "row and whether pivots are at the feet or centred; sprites (only when there are few) are " +
        "[x, y from the bottom, width, height, pivotX, pivotY] in Unity's convention, in the order spriteNames gives. " +
        "The picture is for judging the whole cut (red outlines mean a check failed); the list is the source for " +
        "single sprites. Errors: no game linked, a path the game does not have, no .meta yet (Unity has not " +
        "imported it), no real transparency (a painted checkerboard or a white page).")]
    public static async Task<IEnumerable<ContentBlock>> PreviewGameSheetSlicing(
        [Description("The sheet's path inside the game, e.g. Assets/Hero/Hero.png, from the artist or from a clip's sprites; it must have a .meta.")] string texture,
        CancellationToken ct)
    {
        var result = await PipeBridge.CallAsync("preview_game_sheet_slicing", new { texture }, ct);
        var hasImage = result.ValueKind == JsonValueKind.Object
                       && result.TryGetProperty("pngBase64", out var png) && png.ValueKind == JsonValueKind.String;
        return hasImage ? [new TextContentBlock { Text = ReportWithoutImage(result) }, ImageBlock(result)]
                        : [new TextContentBlock { Text = result.GetRawText() }];
    }

    /// <summary>
    /// The report as text with the picture taken out: it travels once, as the
    /// image block. Left in, the base64 would be sent a second time as text —
    /// where an image costs a few hundred tokens, its base64 costs thousands.
    /// </summary>
    internal static string ReportWithoutImage(JsonElement result)
    {
        var node = JsonNode.Parse(result.GetRawText())!.AsObject();
        node.Remove("pngBase64");
        return node.ToJsonString();
    }

    /// <summary>
    /// Wrap a payload's <c>pngBase64</c> as the image block the client sees.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="ImageContentBlock.Data"/> is <b>the UTF-8 bytes of the base64
    /// text</b>, not the decoded image — the SDK writes those bytes straight
    /// into the JSON string, and exposes the decoded form separately as
    /// <c>DecodedData</c>. The name reads like the opposite, which is how this
    /// went wrong: both tools used to hand it
    /// <c>Convert.FromBase64String(b64)</c>, so raw PNG bytes were transcoded
    /// as UTF-8 onto the wire and every byte that is not valid UTF-8 — starting
    /// with the <c>0x89</c> in the PNG signature itself — became U+FFFD. The
    /// client then failed to base64-decode the result.
    /// </para>
    /// <para>
    /// It failed on every frame of every document, blank or not, at any canvas
    /// size, because nothing about it depends on the pixels: the first byte is
    /// already unrepresentable. Passing the text through untouched is the whole
    /// fix; the validity check keeps the guard the old decode gave by accident,
    /// without allocating a second copy of a 4K frame to get it.
    /// </para>
    /// </remarks>
    internal static ImageContentBlock ImageBlock(JsonElement result)
    {
        var b64 = result.ValueKind == JsonValueKind.Object
                  && result.TryGetProperty("pngBase64", out var png)
            ? png.GetString()
            : null;
        if (string.IsNullOrEmpty(b64))
            throw new LightboxOpException("No image returned.");
        if (!Base64.IsValid(b64.AsSpan()))
            throw new LightboxOpException("Lightbox returned an image that is not valid base64.");
        return new ImageContentBlock { Data = Encoding.UTF8.GetBytes(b64), MimeType = "image/png" };
    }

    private static JsonElement ParseJsonArg(string json, string name)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                throw new LightboxOpException($"{name} must be a JSON array.");
            return doc.RootElement.Clone();
        }
        catch (JsonException e)
        {
            throw new LightboxOpException($"{name} is not valid JSON: {e.Message}");
        }
    }
}
