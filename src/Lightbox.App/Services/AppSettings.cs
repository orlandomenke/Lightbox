using System.Text.Json;
using Lightbox.Core.Documents;

namespace Lightbox.App.Services;

/// <summary>
/// The preferences that are not about pixels.
/// </summary>
/// <remarks>
/// Deliberately small, and deliberately separate from anything a document
/// carries. Invariant 4 says a setting that reaches pixels lives on the stroke,
/// so that an artist returning to a scene after a month finds it exactly as
/// they left it. What is left over — how often to autosave, where the last
/// project was — is about the person and belongs here.
/// </remarks>
public sealed class AppSettings
{
    /// <summary>
    /// Minutes between autosaves. Zero turns it off.
    /// </summary>
    /// <remarks>
    /// A minute by default. Autosave writes the whole document, and at this
    /// app's sizes that is milliseconds, so the cost of being generous is
    /// nothing next to the cost of losing a drawing.
    /// </remarks>
    public double AutosaveMinutes { get; set; } = 1;

    /// <summary>
    /// Onion skin, which is a property of the artist, not of the artwork.
    /// </summary>
    /// <remarks>
    /// Here rather than in the document because onion skin never touches
    /// pixels — it is a drawing aid, on the view-only side of invariant 5 —
    /// and because an animator's depth and falloff are how *they* work, not
    /// something each scene should be asked again. Here rather than in the
    /// workspace for the same reason: rearranging panels must not change how
    /// far back you can see.
    /// </remarks>
    public OnionSettings Onion { get; set; } = new();

    /// <summary>
    /// The motion trail, here for the same reason <see cref="Onion"/> is: a
    /// drawing aid that never reaches pixels, set up the way the artist works.
    /// </summary>
    public MotionTrailSettings Trail { get; set; } = new();

    /// <summary>
    /// What you had open last. See <see cref="RecentItems"/> for why it lives
    /// with the person rather than with any document.
    /// </summary>
    public RecentItems Recent { get; set; } = new();

    /// <summary>Where character libraries live — see <see cref="LibrarySettings"/>.</summary>
    public LibrarySettings Library { get; set; } = new();

    /// <summary>
    /// How fonts are found and whether they travel — see
    /// <see cref="FontSettings"/>.
    /// </summary>
    /// <remarks>
    /// Here rather than on the document because neither switch can change a
    /// picture: text is baked to contours when it is set, so a document renders
    /// the same whatever these say. What they decide is where an artist may pick
    /// a font from and how portable the file they save is.
    /// </remarks>
    public FontSettings Fonts { get; set; } = new();

    /// <summary>
    /// How far a frame's ink area may drift from the shot's median before the
    /// volume checker flags it, as a fraction (0.10 = ten percent).
    /// </summary>
    /// <remarks>
    /// With the onion settings for the same reason they are here: the checker
    /// reads the drawing and never touches it, so this is a property of the
    /// artist's eye, not of any document. Ten percent is where drift starts
    /// reading as off-model rather than as line-weight noise.
    /// </remarks>
    public double VolumeTolerance { get; set; } = 0.10;

    /// <summary>
    /// Show the start screen when the application opens.
    /// </summary>
    /// <remarks>
    /// On by default now that there is one. Escape still leaves you on a blank
    /// untitled document, so "open it and draw" is a keystroke rather than a
    /// setting — but somebody who only ever wants that can turn the screen off
    /// from the screen itself.
    /// </remarks>
    public bool ShowStartScreen { get; set; } = true;

    /// <summary>
    /// How big the panels, bars and menus are drawn, as a factor (1.0 = 100%).
    /// See <see cref="Services.UiScale"/> — the canvas is never scaled by it.
    /// </summary>
    /// <remarks>
    /// About the person and their screen, never the artwork: it changes no
    /// pixel of any document, so it lives here and not in a workspace —
    /// switching workspaces must not change how big the text is.
    /// </remarks>
    public double UiScale { get; set; } = 1.0;

    /// <summary>
    /// The theme: "Dark" (Dark-lit, the default) or "Light" (Studio grey) —
    /// Avalonia's theme-variant names, because that is what selects the
    /// palette's theme dictionary (Q203).
    /// </summary>
    /// <remarks>
    /// About the person and the room they draw in, never the artwork: a theme
    /// changes no pixel of a document, and a dark room and a bright one want
    /// different chrome. Anything but "Light" reads as Dark, so a hand-edited
    /// file can only ever land on a theme that exists.
    /// </remarks>
    public string Theme { get; set; } = "Dark";

    /// <summary>
    /// Whether to open a console window at startup for the diagnostic traces.
    /// </summary>
    /// <remarks>
    /// Off, and it stays off unless somebody deliberately turns it on from
    /// <b>Help</b>. It is remembered rather than asked each time because the
    /// use for it is "turn this on, restart, and make the problem happen
    /// again" — a switch that forgot itself between runs would be no use for
    /// the one job it has.
    /// </remarks>
    public bool ShowDiagnosticsConsole { get; set; }

    /// <summary>
    /// Present each frame through the desktop compositor instead of straight
    /// to a swap chain. Off, because the swap chain is measurably faster.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>An escape hatch rather than a preference, and named for what it
    /// does.</b> Measured on the owner's machine, 2026-08-26, same build and
    /// same brush across two sessions of about six thousand pointer events:
    /// presenting to a low-latency swap chain took <c>publish -&gt; drawn</c>
    /// from <b>52.07 ms to 30.67 ms</b>, the wait for a visual pass from 21.27
    /// to 10.19, and delivered 544 frames where the compositor route delivered
    /// 381. Ink arrived in 11.3-event batches instead of 16.8, which is the
    /// half an artist feels as chunkiness rather than as lateness.
    /// </para>
    /// <para>
    /// The trade is real and was audited before this became the default: the
    /// swap chain gives up DWM compositing, so window transparency and blur
    /// effects go with it. Lightbox uses none — no transparency hint, no
    /// acrylic, no mica, and B255 already draws popups inside the window
    /// rather than as native ones. Every <c>Background="Transparent"</c> in the
    /// XAML is a control inside a window, which Skia composites itself.
    /// </para>
    /// <para>
    /// It exists at all because a graphics driver can refuse a swap chain in
    /// ways a test cannot predict, and "turn it off and restart" has to be
    /// reachable by somebody whose window will not draw. Read once at startup —
    /// a platform option cannot change while the app runs.
    /// </para>
    /// </remarks>
    public bool PresentThroughDesktopCompositor { get; set; }

    /// <summary>
    /// Whether to autosave over the document's own file once it has one,
    /// rather than only to the recovery copy.
    /// </summary>
    /// <remarks>
    /// Off by default, and that is not timidity: silently rewriting the file
    /// someone opened takes away the ability to close without saving, which is
    /// a real editing move. Someone who wants it can say so.
    /// </remarks>
    public bool AutosaveInPlace { get; set; }

    /// <summary>
    /// Whether a save stores a rendering of a big drawing beside its strokes, so
    /// reopening it does not replay every mark (B30).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>On by default, which is the opposite of Photoshop's answer to the same
    /// question, and deliberately.</b> Adobe writes a PSD's flattened composite
    /// only when <em>Maximize File Compatibility</em> is on, because for them it
    /// buys interoperability with other applications and costs size. Here it
    /// buys the difference between a painting that opens now and one that opens
    /// in a hundred seconds, and it has to survive travelling to another machine
    /// to do that — which is exactly why Q60 put the pixels in the document
    /// rather than in a sidecar.
    /// </para>
    /// <para>
    /// So the switch is for the artist who would rather have the megabytes: a
    /// checkpointed painting is mostly checkpoint by weight, since the stroke
    /// record gzips about six times over (Q65) and a checkpoint is already
    /// compressed. Turning it off takes the stored pixels out of the open
    /// document as well as stopping new ones — absent, not merely unused.
    /// </para>
    /// </remarks>
    public bool RasterCheckpoints { get; set; } = true;

    /// <summary>
    /// Render the playback range in the background while the artist is idle, so
    /// pressing play finds it ready (playback phase 2b, Q214).
    /// </summary>
    /// <remarks>
    /// On by default, the owner's choice: the cost is CPU — fans and battery — for
    /// a few seconds after an edit, and it stops the moment a stroke begins or
    /// play is pressed. The switch is for a laptop on battery.
    /// </remarks>
    public bool WarmPlaybackAtIdle { get; set; } = true;

    /// <summary>
    /// The pitch a new grid guide is made with, in document pixels.
    /// </summary>
    /// <remarks>
    /// A preference rather than document data, and the distinction matters:
    /// once a grid exists its spacing lives on the guide, so changing this
    /// never moves a lattice somebody already drew against. Invariant 4 is
    /// about pixels and this never reaches them, but the same reasoning
    /// applies — a setting must not reach back into finished work.
    /// </remarks>
    public double GridSpacing { get; set; } = 32;

    /// <summary>How close a point must be to a guide to be pulled onto it, in document pixels.</summary>
    public double SnapTolerance { get; set; } = 12;

    /// <summary>Whether guides constrain what is drawn — the shortcut bar's snap switch.</summary>
    /// <remarks>
    /// A working state, kept here rather than in the document for the reason onion
    /// skin is: the guides are authored and saved, and whether you are drawing
    /// against them this minute is not part of the drawing. It was documented as
    /// surviving the session through settings long before anything wrote it, so it
    /// came back on at every launch.
    /// </remarks>
    public bool SnapToGuides { get; set; } = true;

    /// <summary>Whether the canvas is shown through the camera rather than as the world.</summary>
    /// <remarks>
    /// Remembered beside <see cref="SnapToGuides"/> so the shortcut bar comes back
    /// the way it was left. It means nothing on a document with no camera, which
    /// is why it can be app-wide: a document that never adds one is not looked
    /// through anything, whatever this says.
    /// </remarks>
    public bool ViewThroughCamera { get; set; }

    /// <summary>How many rays a new vanishing point is drawn with.</summary>
    /// <inheritdoc cref="GridSpacing" path="/remarks"/>
    public int VanishingPointRays { get; set; } = Lightbox.Core.Documents.Guide.DefaultRays;

    /// <summary>How many heads tall a new character height scale is.</summary>
    /// <inheritdoc cref="GridSpacing" path="/remarks"/>
    public int HeightScaleHeads { get; set; } = 6;

    /// <summary>
    /// How much of the canvas height a new character height scale stands in.
    /// </summary>
    /// <remarks>
    /// A fraction rather than a head height in pixels, because the head height
    /// that reads as a figure on a 1080-high scene is the wrong one on a 4K
    /// scene — and the thing an artist means by "that is my default character"
    /// is the proportion, not the pixel count. Applied when the scale is
    /// placed and never afterwards: once it is on the canvas its size is
    /// document data, and a preference must not reach back into it.
    /// </remarks>
    public double HeightScaleFill { get; set; } = 0.7;

    /// <summary>
    /// Whether the brush belongs to the tool or to the drawing —
    /// <c>"Global"</c>, <c>"PerDocument"</c>, or null to let the project type
    /// decide.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Null by default and null is the interesting value: it means "follow the
    /// project", which is the answer that is right more often than either
    /// fixed choice. A comic page and a storyboard want opposite things, and
    /// the same person does both.
    /// </para>
    /// <para>
    /// A string rather than the enum so an unrecognised value in a settings
    /// file written by a newer build falls back to the default instead of
    /// refusing to load — the same reason the canvas quality is one.
    /// </para>
    /// </remarks>
    public string? BrushMemory { get; set; }

    /// <summary>The chosen scope, or null to follow the project type.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public BrushScope? BrushScopeChoice =>
        Enum.TryParse<BrushScope>(BrushMemory, out var scope) ? scope : null;

    /// <summary>How much detail the canvas composites while you work.</summary>
    /// <remarks>
    /// Persisted, which it was not before: somebody who turned it down because
    /// their machine needed it had to turn it down again every launch.
    /// </remarks>
    public string CanvasQuality { get; set; } = "Display";

    /// <summary>
    /// How much detail the canvas composites while an animation is running,
    /// or null to use <see cref="CanvasQuality"/> for playback too.
    /// </summary>
    /// <remarks>
    /// Split from <see cref="CanvasQuality"/> because the two moments want
    /// opposite trades: drawing rewards sharpness on a still image, playback
    /// rewards frames per second on a moving one. Null is the default and the
    /// interesting value — "same as while drawing" — so somebody who never
    /// thinks about it keeps one quality everywhere, and lowering the drawing
    /// quality on a slow machine lowers playback with it. A string for
    /// <see cref="BrushMemory"/>'s reason: an unrecognised value falls back
    /// to the default instead of refusing to load.
    /// </remarks>
    public string? PlaybackQuality { get; set; }

    /// <summary>
    /// What to do with a multi-frame symbol, once the artist has said "don't
    /// ask again". Absent until they do.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Absent is the default and it is the interesting value</b> — it means
    /// "ask me", which is what an artist who has never met the question wants.
    /// Writing a default here would answer a question nobody was asked, which is
    /// exactly what B373 did by timing out into <c>ImportFrames</c>.
    /// </para>
    /// <para>
    /// A string for <see cref="BrushMemory"/>'s reason: an unrecognised value
    /// falls back to asking rather than refusing to load the settings file.
    /// </para>
    /// </remarks>
    [System.Text.Json.Serialization.JsonIgnore(
        Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? SymbolPlacementChoice { get; set; }

    /// <summary>
    /// What a merge does with a drawing whose erasers would reach the layer
    /// below, once the artist has said "remember this" (Q264): keep its strokes
    /// by cutting them, or flatten it to pixels. Absent until they do.
    /// </summary>
    /// <remarks>
    /// Absent means ask, for <see cref="SymbolPlacementChoice"/>'s reason — and a
    /// string for the same reason too: a value this build does not know falls
    /// back to asking rather than refusing to load the file.
    /// </remarks>
    [System.Text.Json.Serialization.JsonIgnore(
        Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? MergeEraserChoice { get; set; }

    /// <summary>
    /// Memory for pictures, in megabytes, when the artist has set it (Q221).
    /// </summary>
    /// <remarks>
    /// Absent unless set: unset is an eighth of whichever machine this is, so a
    /// settings file carried to another computer does not carry this one's size
    /// with it. Replaces the still-image "frame cache" figure, which was never
    /// saved.
    /// </remarks>
    [System.Text.Json.Serialization.JsonIgnore(
        Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? MemoryForPicturesMb { get; set; }

    /// <summary>
    /// Whether a human picked the canvas quality.
    /// </summary>
    /// <remarks>
    /// The one thing that lets the app react to a software-rendering machine
    /// without ever overruling a person. Until this is set, the stored value
    /// is a default the app is free to revise; after it, it is a decision.
    /// </remarks>
    public bool CanvasQualityChosen { get; set; }

    /// <summary>
    /// Composite layers on the GPU instead of the CPU (B125, experimental).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Off by default, and it is a measurement instrument rather than a
    /// preference.</b> The GPU path uploads every layer every frame until its
    /// textures are resident, which on integrated graphics competes with the CPU
    /// for the same memory bus — so it may be *slower*, and the only way to find
    /// out on a given machine is to switch it on and write a render report.
    /// </para>
    /// <para>
    /// It became a setting because it needs to be switchable by the person doing
    /// the measuring, and an environment variable is a poor instrument for that.
    /// <c>LIGHTBOX_GPU_COMPOSITE=1</c> still forces it on, which is what a
    /// headless or scripted run needs.
    /// </para>
    /// </remarks>
    [System.Text.Json.Serialization.JsonPropertyName("GpuCompositing")]
    [System.Text.Json.Serialization.JsonIgnore(
        Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? LegacyGpuCompositing { get; set; }

    /// <summary>
    /// Where this install composites: on the card, on the processor, or
    /// whichever the machine turns out to be faster at.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Auto by default, which is the change: the path is measured rather than
    /// avoided.</b> It shipped off-by-default as a measurement instrument, on the
    /// argument that the GPU path uploads every layer every frame and may be
    /// slower on integrated graphics. That argument was right and it has been
    /// answered — the leak that made it dangerous is fixed (B179), and the same
    /// entry's capture says playback is better with it on: mean lateness 7.85 ms
    /// against 13.06, worst 96 ms against 1326. What remains true is that it
    /// cannot be right on <em>every</em> machine, and that is what Auto is for.
    /// </para>
    /// <para>
    /// <b>Auto is not "on".</b> <see cref="GpuComposeProbe"/> blends the
    /// same passes both ways on the machine it is running on and takes the
    /// faster, which is the only thing that catches a software rasteriser
    /// reporting itself as a GPU. An explicit choice always wins over it.
    /// </para>
    /// <para>
    /// <c>LIGHTBOX_GPU_COMPOSITE=1</c> still forces the card on, whatever this
    /// says, which is what a headless or scripted run needs.
    /// </para>
    /// </remarks>
    [System.Text.Json.Serialization.JsonConverter(
        typeof(System.Text.Json.Serialization.JsonStringEnumConverter))]
    public GpuComposeMode GpuCompositingMode { get; set; } = GpuComposeMode.Auto;

    /// <summary>
    /// Record the pen's tilt and the hand's speed <em>even when the brush in
    /// hand reads neither</em>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>This is an override, not the switch.</b> Ordinarily the brush decides
    /// — a brush with tilt curves records tilt, one without records none — and
    /// that needs no preference at all, because response was always the brush's
    /// business (<c>PenAxisUse</c>). Recording axes nobody reads is measurably
    /// expensive: 113 bytes a point, 1.70× the saved document, on an
    /// application whose unit of work is two hundred drawings.
    /// </para>
    /// <para>
    /// <b>What it buys is the ability to change your mind.</b> Brush settings
    /// stay editable forever — a stroke carries its own snapshot and can be
    /// retuned months later — while the hand's motion happened once. Without
    /// this, adding a tilt curve to a stroke drawn with a plain brush does
    /// nothing at all, silently, because absent axes contribute the neutral
    /// value by design. On, the numbers are there when the artist wants them.
    /// </para>
    /// <para>
    /// <b>A preference rather than a document or project option</b>, for the
    /// reason workspaces are: whether a pen reports tilt at all, and whether
    /// its owner wants it in the record, is a property of the person and their
    /// hardware, not of the artwork. Opening somebody else's file must not
    /// start recording axes your tablet cannot supply, and moving a drawing
    /// between machines must not change what the next stroke stores.
    /// </para>
    /// <para>
    /// <b>Turning it off later never touches art already made.</b> Points that
    /// recorded tilt keep it and keep rendering with it — invariant 4, which
    /// exists so that changing a preference cannot repaint finished work. The
    /// setting decides what the *next* stroke captures and nothing else.
    /// </para>
    /// </remarks>
    public bool AlwaysRecordPenAxes { get; set; }

    /// <summary>
    /// How far the brush ring's line stands off the artwork, 0 to 1.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Chrome, not a brush setting, which is why it lives here.</b> Invariant
    /// 4 keeps anything that decides a pixel of the drawing on the stroke, so
    /// changing a preference can never repaint finished work. The ring is drawn
    /// over the composite and recorded nowhere, so it is free to be a preference
    /// — and it has to be one, because the right answer depends on the panel and
    /// the eyes in front of it rather than on the document.
    /// </para>
    /// <para>
    /// Read at draw time through <c>CursorContrast.ClampContrast</c>: this is a
    /// file an artist can open in an editor, and a 0 in it would make the ring
    /// disappear with nothing in the interface to say why.
    /// </para>
    /// </remarks>
    public double BrushRingContrast { get; set; } = Rendering.CursorContrast.DefaultContrast;

    /// <summary>The width of the brush ring's line, in screen pixels.</summary>
    /// <inheritdoc cref="BrushRingContrast" path="/remarks"/>
    public double BrushRingWidth { get; set; } = Rendering.CursorContrast.DefaultWidth;

    /// <summary>
    /// Mark the X-sheet's frame numbers where the camera or the armature is
    /// keyed.
    /// </summary>
    /// <remarks>
    /// <b>Off, and the default is the decision.</b> The X-sheet is the exposure
    /// sheet — ink, and what is exposed when — which is exactly why camera moves
    /// and bone poses are not in it. A mark that appeared by default would put
    /// non-drawing tracks back into the grid by the back door, on every document
    /// including the ones that have neither. Somebody who wants to know that
    /// frame 9 carries a pose while they read the sheet can ask for it.
    /// </remarks>
    public bool MarkOffSheetKeys { get; set; }

    /// <summary>
    /// Whether generated inbetweens are cleaned toward the keys either side as
    /// they are made (Q294).
    /// </summary>
    /// <remarks>
    /// <b>Off, and that is the owner's rule rather than a default.</b> Nothing
    /// tidies a drawing nobody asked to have tidied; an artist who wants every
    /// generated inbetween cleaned says so once, here or on the timeline bar.
    /// It reaches only drawings the inbetweener has just made, never a key or a
    /// breakdown, and the cleaned drawing is the one written — in the same undo
    /// step as the insert.
    /// </remarks>
    public bool CleanNewInbetweens { get; set; }

    /// <summary>
    /// Whether each inbetween ＋ Inbetween makes is sent for an AI line review
    /// (Q299). Off by default; needs AI on and a provider; the findings wait as
    /// a preview and nothing is written by itself.
    /// </summary>
    public bool ReviewNewInbetweensWithAi { get; set; }

    /// <summary>How the X-sheet shows a cel's drawing: its number, a dot, or a picture (Q282).</summary>
    /// <remarks>
    /// Written by name, so the file says what it means and a reordered enum
    /// cannot change it. Read leniently: a name this build does not know — a
    /// style a newer build added — reads as the default, where the plain string
    /// converter would throw and the whole file would load as defaults.
    /// </remarks>
    [System.Text.Json.Serialization.JsonConverter(typeof(LenientEnumConverter<Controls.XsheetCellStyle>))]
    public Controls.XsheetCellStyle XsheetCellStyle { get; set; }

    /// <summary>
    /// Whether the bone overlay follows the playhead while the animation
    /// plays, rather than being hidden.
    /// </summary>
    /// <remarks>
    /// Off by default, and B152 is the precedent: per-tick overlay work in this
    /// application has already turned out to cost several times what it looked
    /// like. Playback is for watching the animation; somebody checking that a
    /// rigged limb reads through a movement can ask for the rig back.
    /// </remarks>
    public bool AnimateRigDuringPlayback { get; set; }

    /// <summary>What a mark on a held cel does. See <c>HoldDrawing</c>.</summary>
    public string DrawingOnAHold { get; set; } = "StartABlankDrawing";

    /// <summary>
    /// The name <see cref="DrawingOnAHold"/> was stored under before Q197 split
    /// "start a new drawing" into a blank one and a copy.
    /// </summary>
    internal const string LegacyHoldDefault = "StartANewDrawing";

    /// <summary>Whether playback wraps at the end of the range.</summary>
    public bool LoopPlayback { get; set; } = true;

    /// <summary>How wide one timeline frame cell is, in pixels.</summary>
    public double TimelineFrameWidth { get; set; } = 28;

    /// <summary>
    /// Exporting automatically when a document reaches a status.
    /// </summary>
    /// <remarks>
    /// Beside the autosave interval, which is the closest existing thing: a background
    /// action an artist switches on once and then stops thinking about. Off by default,
    /// because it writes files into somebody else's project.
    /// </remarks>
    public AutoExportSettings AutoExport { get; set; } = new();

    /// <summary>
    /// Each project's linked game folder on this machine, by project id (Q302).
    /// Here rather than in the project file, so a shared project carries no
    /// path. Null until a game is linked.
    /// </summary>
    public Dictionary<string, string>? GameLinks { get; set; }

    public static string Path { get; set; } = System.IO.Path.Combine(
        Lightbox.Core.ProfileFolder.Root, "settings.json");

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public string Serialize() => JsonSerializer.Serialize(this, Json);

    public static AppSettings Deserialize(string json)
    {
        try
        {
            var settings = JsonSerializer.Deserialize<AppSettings>(json, Json) ?? new AppSettings();
            settings.MigrateOnionFalloff();
            settings.MigrateGpuCompositing();
            settings.MigrateHoldDrawing();
            return settings;
        }
        catch (JsonException)
        {
            return new AppSettings();
        }
    }

    /// <summary>
    /// Move a never-chosen onion falloff off the old default.
    /// </summary>
    /// <remarks>
    /// On load rather than on save, so it reaches an install that is never
    /// touched again, and only for a value still sitting on the old default —
    /// anything else was set on purpose and is left alone. See
    /// <see cref="OnionSettings.FalloffChosen"/> for what this costs the one
    /// artist who deliberately chose 0.5 before the flag existed.
    /// </remarks>
    private void MigrateOnionFalloff()
    {
        if (Onion.FalloffChosen) return;
        if (Math.Abs(Onion.Falloff - OnionSettings.LegacyFalloff) < 0.0001)
        {
            Onion.Falloff = new OnionSettings().Falloff;
        }
    }

    /// <summary>
    /// Carry the old GPU compositing checkbox onto the three-state mode.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Only <c>true</c> migrates, and that asymmetry is the point.</b> The old
    /// key was a bool that every settings file carried at <c>false</c> whether the
    /// artist had chosen the processor or had never opened the page — the two are
    /// indistinguishable in the file. Reading <c>false</c> as a decision would
    /// leave every existing install pinned to the processor for good, which is the
    /// exact outcome defaulting to Auto exists to prevent. <c>true</c> is
    /// unambiguous: nothing wrote it but a person ticking the box, so it becomes
    /// <see cref="GpuComposeMode.On"/>.
    /// </para>
    /// <para>
    /// The old key is cleared as it is read, so the next save drops it from the
    /// file rather than leaving two keys that can disagree.
    /// <c>ASettingsFileWritesNoLegacyGpuKey</c> is the guard.
    /// </para>
    /// </remarks>
    private void MigrateGpuCompositing()
    {
        if (LegacyGpuCompositing == true && GpuCompositingMode == GpuComposeMode.Auto)
        {
            GpuCompositingMode = GpuComposeMode.On;
        }
        LegacyGpuCompositing = null;
    }

    /// <summary>
    /// Read the retired <c>StartANewDrawing</c> as the new blank default.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Q197, and the same asymmetry as <see cref="MigrateGpuCompositing"/>.</b>
    /// Every settings file written before the split carries
    /// <c>StartANewDrawing</c>, because the whole object is serialized defaults
    /// and all — so an artist who chose it and one who never opened the page
    /// are indistinguishable in the file. It was the default, so it is read as
    /// "no choice made" and follows the new default, which is the behaviour the
    /// owner asked for. The cost lands on the artist who had deliberately
    /// picked the copy, and that artist can pick it again: it is still there,
    /// renamed "Start from a copy".
    /// </para>
    /// <para>
    /// <c>EditTheHeldDrawing</c> is untouched — nothing writes it but a person
    /// choosing it. Rewritten in place, so the next save drops the old name.
    /// </para>
    /// </remarks>
    private void MigrateHoldDrawing()
    {
        if (DrawingOnAHold == LegacyHoldDefault) DrawingOnAHold = "StartABlankDrawing";
    }

    public static AppSettings Load()
    {
        try
        {
            return File.Exists(Path) ? Deserialize(File.ReadAllText(Path)) : new AppSettings();
        }
        catch (IOException)
        {
            return new AppSettings();
        }
    }

    /// <summary>
    /// Write the settings. Failures are swallowed: a preference that will not
    /// persist is an annoyance, and must never be the reason anything else
    /// fails.
    /// </summary>
    public void Save()
    {
        try
        {
            Lightbox.Core.Serialization.DocJson.WriteAtomic(Path, Serialize());
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>The autosave interval as a timespan, or null when it is off.</summary>
    public TimeSpan? AutosaveInterval =>
        AutosaveMinutes <= 0 ? null : TimeSpan.FromMinutes(Math.Clamp(AutosaveMinutes, 0.25, 60));
}

/// <summary>
/// An enum written by name and read forgivingly: an unknown name or a stray
/// number reads as the enum's default rather than failing the whole settings
/// file, which <see cref="AppSettings"/> would otherwise replace with defaults.
/// </summary>
internal sealed class LenientEnumConverter<T> : System.Text.Json.Serialization.JsonConverter<T> where T : struct, Enum
{
    public override T Read(ref System.Text.Json.Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType == System.Text.Json.JsonTokenType.String
        && Enum.TryParse<T>(reader.GetString(), ignoreCase: true, out var value) && Enum.IsDefined(value)
            ? value
            : default;

    public override void Write(System.Text.Json.Utf8JsonWriter writer, T value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToString());
}

