# Exporting to a game engine

## Export for a game engine

**File ▸ Export for a game engine…** asks two things in order — the settings,
then where to put it. Settings first on purpose: choosing a filename before a
format is how you end up with a `.png` holding a folder name.

| | |
| --- | --- |
| **Format** | PNG sequence, sprite sheet, or sprite sheet + Unity. |
| **Trim** | None, union (the default — one box for the whole sequence, so the character cannot jitter), or per frame. |
| **Layout** | Grid, or packed. Packed is tighter on ragged frames and only readable through the sidecar. |
| **Padding** | Transparent gutter around each cell, against an engine's filtering bleeding one sprite into the next. For a [seamless tile](03-tools-and-strokes.md#seamless-tiles) the gutter is filled from the tile's own far edges instead, because the pixel beyond a tile's right edge *is* its left edge, and a transparent one draws a dark seam in the engine. |
| **Background** | See below. |

Controls that do not apply are **not shown** — a PNG sequence has no cells and no
atlas, so it gets no layout picker.

#### Not exporting at all: mark it Ready

The shortcut through this whole section. Right-click a document in the **Project**
panel → **Status**, and set where it is: Design, Draft, In development, Review,
Ready, or Reopened. A coloured dot appears on the row — and appears by itself
the first time a new document is saved, as **Draft**, so fresh work enters the
pipeline without being asked.

Switch on **Configure ▸ Export ▸ Export automatically on a status change**, point
it at a folder, and reaching that status exports the asset there. Finish it, mark
it Ready, and the sheet and its sidecar land where your engine is already looking.
Nobody has to remember to export — and the export nobody remembered is the one
that makes a designer think you have not started.

| Setting | |
| --- | --- |
| **Which status fires it** | Ready by default. A studio that reviews in engine sets Review. |
| **Export preset** | The same presets as the export window. Save one there and it appears here. |
| **Output folder** | Absolute, or relative to the project — `../Game/Assets/Sprites` keeps everything portable. |

Three things worth knowing:

- **It is off until you switch it on.** This writes files into another project, so
  turning it on is your decision, not a default.
- **The status is always saved first.** If the folder is gone or your engine has
  the file locked, you keep the status and get a message. A production field
  should not be hostage to a network share.
- **Re-picking the status something already has does nothing.** Opening the menu
  to check must not re-export.

Status lives in the project index, not in the drawing — so marking something Ready
does not change the artwork file and does not need it open. **Reopened** is kept
separate from In development on purpose: it means *this was Ready and is not any
more*, which is the state a straight-line pipeline cannot express.

#### Normal maps

Tick **Also write a normal map** and the export writes
`<name>_normal.png` beside the sheet — a tangent-space normal map, so an engine
can light your sprites. Off by default: it doubles the texture memory for the
asset, and most 2D games do not light their sprites at all.

It works from the silhouette. The alpha channel says where the drawing is, and
the edge is bevelled inward:

| | |
| --- | --- |
| **Bevel** | How far in from the edge the surface finishes rising, in pixels. |
| **Strength** | How steeply it tilts. 1 is a natural rounded edge. |
| **Green points** | **OpenGL** for Unity and Godot, **DirectX** for Unreal. |

**Get "green points" wrong and the lighting looks inverted** — a character lit
from above reads as lit from below, and every bevel reads as a groove. Nothing
about the result will point at the setting, so it is worth knowing which your
engine wants. The mnemonic: on an OpenGL-convention map, green is bright at the
*top*. Choosing the Unity format does not change this for you, because a flipped
green is something you should see and set rather than have swapped underneath
you.

The map is generated from the finished sheet, so it lines up with it exactly —
trim, padding and packing included. And no preview light is ever baked into it:
what ships is the surface, not how it looked while you were judging it.

*Reading a drawing for real shape — knowing a cheek is round and a sleeve fold is
a crease — is a later tier. This one bevels the silhouette, which is what makes a
flat sprite catch a light at all. An interactive panel with a draggable preview
light is Planned.*

#### Presets, which are the actual point

"One click" is a claim about the *second* export. Three are built in:

- **Character sprites** — union trim, grid, background detection on.
- **Packed atlas** — per-frame trim, packed, one pixel of padding.
- **Backdrop** — no trim, keep everything including the paper.

A document painted as a **seamless tile** is never trimmed, whichever preset you
pick — a trimmed tile is no longer a tile — and its padding is extruded as the
table above describes. The status line says so when it happens.

Type a name and press **Save** to keep your own; they are marked **◈** and only
yours can be deleted. The preset you exported with last is selected next time.

When an export finishes, the status line says what came out — frame count, sheet
size, layout — **and names every layer it left out**.

#### Exporting a whole folder, not one drawing

Everything above is **File ▸ Export for a game engine…**, which exports the
drawing you have open. A project can do it the other way round: declare a preset
on a folder and export the folder.

**Giving the folder an Export preset** — in the project manager's **Assets**
tab, from the row's share picker — does two
things: it sets the settings *and* it says **where one file ends**. A preset can
produce one file per document, one per folder inside it, or **one file for the
whole subtree**: the knight's walk, run and idle packed into a single sheet, with
a frame tag naming each so an engine can still tell them apart.

**Right-click a folder ▸ Export this folder…** runs it, and counts before it
writes — *"2 files from 47 documents, 3 held back by status"*. Or run it from
the project manager's **Export** tab: the tab shows every artifact the plan
would produce, and **▶ Run export…** writes them all into a folder you pick —
the same plan, the same runner, so the two cannot disagree.

**What holds several documents, precisely.** A **sprite sheet** — plain,
Unity, Godot or Unreal — takes any number: the frames concatenate in order,
every document becomes a **frame tag** naming its range so the engine can tell
the clips apart, and each frame keeps its own document's frame rate, pivot,
anchors and collision shapes (a 12 fps walk and a 24 fps dash coexist in one
file, each on its own clock). Two formats refuse rather than exporting the
first document silently: a **PNG sequence**, because numbered frames in a
folder cannot say where one animation ended, and a **GameMaker sprite**,
because that is one animation with one origin and one image speed. Both say so
and write nothing.

**One drawing vs. many is a question of door, not of capability.** **File ▸
Export for a game engine…** exports the drawing you have open — one file from
one document, always. To put several documents into one file, use the project
side: declare the preset on their folder as **one artifact** and run the folder
or the Export tab.

*Which folder declares what, and how declarations are seen and taken back, is in
[Documents and
projects](02-documents-and-projects.md#how-a-folder-is-exported).*

#### Which engines this already covers

| Engine | What you need |
| --- | --- |
| **MonoGame**, **Raylib** | Nothing extra. Both load a PNG and take source rectangles you supply, and the sidecar is that list. |
| **Unity** | The Unity format below, which adds an importer script. |
| **Godot** | The Godot format below, which adds a GDScript importer. |
| **Unreal** | The Unreal format below, which adds a Python importer. |
| **GameMaker** | The GameMaker format below, which needs no importer at all. |

**For Unity** the exporter writes the sheet, the sidecar and a small importer
script. Drop them under `Assets/`, then **Assets ▸ Lightbox ▸ Import selected
sheet**: it slices the sprites, sets each pivot, and builds an animation clip per
tag with the right frame durations and any events you marked. It needs Unity's
**2D Sprite** package, which every 2D template already has. Lightbox never
touches Unity's own `.meta` files — Unity owns those.

To change the art, export again over the same sheet and import again. The second
import **updates** what the first made: each sprite keeps its identity, so
prefabs, scenes and animators that use it still point at it, and each tag's clip
(`Run.anim`) is rewritten where it is rather than copied beside itself. The clip's
frames, timing, looping and events come from Lightbox each time, so an event
added to that clip by hand in Unity is replaced; anything else on the clip, and
borders set in the Sprite Editor, are kept. The importer script is written only
when none is there yet, so an edited one survives — which also means a project
that has the script from an export before December 2026 keeps that older one,
which keyed clips of eleven or more frames out of order and duplicated clips on
re-import. Delete `LightboxSheetImporter.cs` and export again to get the current
one.

**For Godot** you get the sheet, the sidecar and `lightbox_import.gd`. Put all
three anywhere under `res://`, open the script in Godot's script editor and run
it (**File ▸ Run**, or Ctrl+Shift+X): it finds every Lightbox sheet in the
project and writes a `SpriteFrames` beside each one, with an animation per tag,
the right frame timings, and looping set as you tagged it. Point an
`AnimatedSprite2D` at that resource and it plays.

Two things worth knowing. **Lightbox writes no `.tres` itself** — the resource
is built by Godot's own API inside that script, which is why it stays correct as
Godot changes rather than being a format we guessed at. And if you have a pivot
set, the sidecar carries a per-sprite offset for it, because Godot measures a
sprite's offset from the middle of the region rather than as a fraction of it.
Godot 4; on 3.x the frame timings would be dropped without saying so. Lightbox
never touches `project.godot` or the `.godot/` cache — Godot owns those.

**If the document has a rig**, the Godot export also writes `<name>_rig.json`
and `lightbox_import_rig.gd`. Run that script the same way and it builds a
**Skeleton2D** scene beside each rig file — the bones as `Bone2D` nodes with
their rest transforms, and an `AnimationPlayer` whose animation plays the
motion **exactly as you saw it**: IK, constraints, spline chains and jiggle
are already baked into the per-frame samples, so nothing in the engine has to
re-solve anything. A document with no rig writes neither file.

## Writing a clip back into the game

The other direction: a game whose characters run on placeholder animation, and
you redrawing it clip by clip without ever leaving the game broken.

Open the **Game clips** panel from **View ▸ Dockers ▸ Game clips** — it is not
in any workspace until you ask for it. **Link…** picks the Unity project (the
folder with `Assets` and `ProjectSettings` in it). With a Lightbox project
open, the link is remembered for that project on this computer, so reopening it
finds the game again; without one it lasts until you quit. The project file
itself only notes that it draws for a Unity game — never where the game is — so
sharing or committing the project publishes no folder of yours, and a teammate
opening it is asked to link their own copy. The game folder has to be on this
computer: a network share or network drive is refused, because Lightbox never
connects out to read one. **Rescan** reads the game again after you add clips or
re-cut a sheet in Unity.

The panel lists every sprite clip by folder — usually one folder per character
— with its length and rate, and says when a clip shares sprites with others
(redrawing one changes them all). Tick the clips to work on and press **Open
selected**: each opens as its own document named after the clip, inside the
project when one is open. A clip that cannot open is named with the reason;
the others still open.

An agent connected over MCP (see *Working with an agent* in the AI section) can
do the same three things you can short of writing: `list_game_clips` lists the
linked game's clips, `open_game_clip` opens one as the document it is working
on, and `preview_write_back` returns the check described below without writing
anything: every sprite's status and reason, and a picture with a row per drawn
or blocking sprite (blocking ones first, up to eleven), the game's cell on the
left and the redraw on the right with the pivot marked, small cells enlarged by
whole pixels. It also reports what would happen to the clip's timing (see
*Timing goes back too* below): the changes, the keys before and after, or the
reason the timing would be left alone. When a sprite it would write is also
shown by other clips, it says so, because writing changes those clips as well.
Linking a game is also
what lets a connected agent see it: once linked, the agent can open any sprite
clip in that game and is shown the game's own pictures, which go to whichever
AI provider the agent uses — worth knowing before you link art under an NDA. It works only on the game you linked: it
cannot choose a folder, and it can open only a clip the panel would list. It is
told the game's name, never where on your computer it is. **Writing back is
yours**: there is no tool that writes to the game, so an agent's redraw reaches
the game only when you press **Write** in the window below.

A clip opens with the game's own sprites on a locked, dimmed **Placeholder**
layer that is never exported, and an empty **Drawing** layer above it, timed the
same way: a new drawing wherever the game shows a new sprite. Every frame is
lined up on the character's pivot, so the feet stay on one line however the
sprites were cut. Draw over the placeholder on any layers you like — everything
that would export is what goes back.

**Saving writes it back.** On a clip document, **File ▸ Save** (Ctrl+S) and
**Save as…** save the document and then write your drawings and timing into
the game straight away, when nothing needs a decision. While it does, the
window takes no input, and a write that takes more than a moment covers the
canvas with *Writing back to …*. The status line says what was written, what was
not, any note the window would have shown, and where the originals were
copied. Saving again with nothing new writes nothing. Your document is
always saved, whatever happens to the game:

- **The write-back window opens** when it has something you can decide: ink
  past a cell, a sprite another clip also shows, a sheet with a painted
  checkerboard, or new timing that ends before one of the clip's animation
  events (Unity would keep the event, but it would never fire). Nothing is
  written to the game until you press its button.
- **The status line says why, and nothing opens**, when only something outside
  the window can fix it: no game linked on this computer, a sprite or the
  clip's timing changed in Unity since you opened the clip (reopen it), or
  one sprite drawn two different ways.
- A drawing the clip has no sprite for writes the other cells, and the status
  line says the timing was not written.

Only a save you ask for reaches the game. Autosave, crash recovery and the
*save changes?* question when you close a tab save the document alone, and so
does anything an agent does through MCP.

**File ▸ Write back to game…** opens that window yourself, to look before
writing. It previews and writes nothing until you say so:

- **Game project** — the Unity folder the clip came from: the linked one, or
  the last one used this session; **Browse…** picks another. A folder without the clip
  in it is said so, by name.
- **One row per sprite** — the cell as the game shows it now beside the cell as
  it will be, which frames show it, and what will happen to it:
  - *Will be written* — drawn, and nothing in the way.
  - *New sprite* — a drawing in a clip you started with **New game clip** that
    has no sprite yet; it is added to the sheet (see *Starting a clip empty*).
  - *Not drawn yet* — left exactly as the game has it, so a half-finished clip
    still plays.
  - *Ink past its cell* — you drew outside the sprite's rectangle. A cell on a
    shared sheet cannot grow without overlapping its neighbour, so either tick
    **Cut the ink off at the cell's edge** or redraw it inside.
  - *Two different drawings* — the game shows this sprite twice and you drew
    it two ways; one cell holds one drawing.
  - *Changed in the game* — someone edited that sprite, re-cut the sheet, or
    another clip's write-back got there first since this clip was opened.
    Lightbox will not write over work it never saw; reopen the clip.
  - *Also shown by …* — another clip uses the same sprite and changes with it.
- **Each sheet** the write touches, with the cells it will change outlined — the
  picture to check on an atlas a dozen clips share.

Anything that stops the write is listed in amber at the top, and **Write back**
stays off until it is resolved. When you press it, Lightbox rewrites the sheet
beside the original, decodes the result again and refuses unless every pixel
outside your cells is byte-for-byte what it was; only then does it replace the
sheet. The original is copied first to Lightbox's own folder, never into the
game project, and the window says where. The `.meta` file is not touched,
except to add the new sprites of a clip you started empty (*Starting a clip
empty*, below), so Unity's sprites, controllers and prefabs need nothing.

**An open Unity Editor picks it up straight away.** If the game is open in
Unity, Lightbox asks that Editor to refresh right after anything is written:
a write-back, *Make transparent*, *Write slicing* or *New game clip*. The result line then ends
with *The open Unity Editor has picked it up.* This works through Unity's own
command-line tool (`unity`, version 1.1 or later). The game needs Unity's
Pipeline package (`com.unity.pipeline`) for that tool to reach the Editor.
There is nothing to switch on. Without the tool, the package or an open
Editor, nothing is said and nothing goes wrong: Unity reimports the picture
when you switch back to it, as before. Lightbox only ever asks Unity for its
own *Assets ▸ Refresh*. It never runs code in the Editor or changes its
selection, and it never enters Play Mode. A refresh does everything Unity's own
menu item does, though. Scripts waiting to compile are compiled even if you
turned Auto Refresh off, and if the game is playing in the Editor, that can
stop play.

**Timing goes back too.** Retime the **Drawing** layer and the clip follows on
the next write-back. Lengthen or shorten a hold, drag drawings into a
different order, delete a drawing, or show a drawing again further on. Each
drawing remembers which sprite it was made for, so its key follows it, and so
does its picture: after a swap, each sprite still gets its own drawing. The
window says what will change above the sprite rows, for example *Hero_1 holds
3 frames instead of 2* or *the clip runs 7 frames instead of 6*. A timing
change on its own is enough to enable **Write back**. Lightbox rewrites only the
clip's sprite keys in the `.anim`, and its length when that changed. Every
other curve, event and setting is left exactly as Unity wrote it, and a clip
whose timing you did not change is not rewritten at all. The `.anim` is copied
to the same backup folder first. Things to know:

- **Only sprites the clip already has.** A drawing you added is *not written
  — the clip has no sprite for it*. While one is on the layer, the clip's
  timing is left as it is, though your drawings still go into their cells.
  The exception is a clip you started in Lightbox with **New game clip**
  (*Starting a clip empty*, below), whose sheet grows a sprite for every new
  drawing.
- **Changed in Unity too?** If someone retimed the clip in Unity since you
  opened it, and you retimed it differently here, nothing is written until you
  reopen the clip. If only Unity changed it, Unity's timing is kept.
- **Only one renderer.** A clip that also drives a second renderer, or animates
  another object reference such as a material, keeps its timing. The window
  says why.
- **The Placeholder layer keeps the old timing.** It is the game as it was when
  you opened the clip. Reopen the clip to see the game's new timing under your
  drawings.
- **Clips opened by an older Lightbox** have their timing left alone. If
  their Drawing layer has been retimed, nothing is written at all, because
  their drawings can no longer be matched to their sprites. Reopen the clip.

**A sheet with no real transparency keeps its background.** Some downloaded
sheets have no see-through pixels at all. Some are saved as RGB, with no alpha
channel. Others are RGBA files whose every pixel is opaque, sprites on a white
page, say. On such a sheet the parts of a cell you left empty cannot be made
see-through. So Lightbox lays your drawing on the sheet's own background colour,
the colour all round its edge, and an RGB sheet stays RGB. Soft edges blend
into that colour, the way the game will show them. The window says so under the
list, with the colour: *Assets/Hero.png has no transparency, so each redraw is
laid on its background colour, #ffffff, read off its edge.* A sheet with any
see-through pixel is written exactly as you drew it.

If its edge is not one colour, the sheet is refused, and the window
gives the colours it found. The usual cause is a checkerboard painted into the
pixels, the "transparent" pattern an image editor shows, saved as colour. That
sheet already shows a checkerboard round every sprite in the game.

**Making a checkerboard sheet transparent.** Under the refusal the window offers
**Make the sheet transparent…**. Press it and Lightbox looks for the checkerboard
along the sheet's edge: two colours alternating all the way round. If it finds
one, it shows the sheet as it would come out, names the two colours, says how
many pixels go and where the original will be copied. Nothing is written yet.
Check the picture, then press **Write it to the game**, which appears under the
explanation, to do it.

- Only checkerboard joined to the sheet's edge goes. A white highlight or a grey
  shadow enclosed by a figure stays, even where it matches a square's colour.
  The same holds for a patch of checkerboard trapped between a figure's legs.
- A glow or a shadow that was painted *over* the checkerboard keeps it showing
  through. The checker under it is tinted, so it is not checker any more, and no
  tool can tell it from the art. The preview shows where. A sheet like that
  needs re-exporting from wherever it came from.
- Edge pixels that were smoothed against the checkerboard keep a faint fringe.
- The original is copied to Lightbox's own folder first, never into the game
  project, and the window says where. An RGB sheet is written back as RGBA,
  the one way a PNG can hold transparency. The `.meta` and `.anim` are not
  touched.
- Every clip that uses the sheet changes with it. The clip you have open carries
  on; any other open clip on that sheet sees its sprites as changed in the game,
  and needs reopening.

If the edge is not a checkerboard Lightbox recognises, it says so and writes
nothing. Then the fix is outside Lightbox: re-export the sheet with an alpha
channel, and reopen the clip.

A write-back changes the clip document too — it remembers what it wrote, so the
next one can tell your own change from someone else's. A write-back from Save,
or from the window that Save opened, saves the document again by itself. After
opening the window from the menu, **save the clip afterwards**. The menu
command has no key by default; give it one in **Edit ▸ Configure ▸ Shortcuts**
under *File*.

### Slicing a game sheet

A sheet Unity has not been told how to cut — or one its **Automatic** slicing
gets wrong, joining neighbours through a faint halo — can be cut by Lightbox
instead. **File ▸ Slice game sheet…** takes a PNG in the linked game (type its
path, as `Assets/Hero/Hero.png`, or **Browse…**) and shows the cut before
anything is written:

- **Every sprite boxed**, trimmed to its ink, in reading order: top row first,
  left to right. New sprites are named as Unity's Sprite Editor names them,
  `Hero_0`, `Hero_1`, ….
- **Each pivot** as an amber dot. On a row of figures it sits at the feet — the
  middle of what touches the ground, not the middle of the box, so a punch or a
  trail flying out to one side does not drag the body sideways between frames —
  on the row's **ground**, the amber line under it. The ground is where most of
  the row stands: a jump stays in the air instead of being stood on the ground
  (its pivot is below its box, and Unity takes that as it is), and one slash
  dipping below the feet does not lift everyone else off it.
- **Effects rows.** A row whose sprites share no ground — fireballs, explosions
  — has no line, and each pivot sits at its sprite's centre, so a blast grows
  from where it is rather than hopping as it plays. The window names these rows;
  if it guessed wrong, set those pivots in Unity's Sprite Editor.
- **Five checks**, ticked or crossed: no two boxes overlap (so writing one
  sprite back can never change another); at most 2% of the drawing is left out
  of every box, counting faint pixels for as little as they show; one figure
  per box, side by side or stacked; every box trimmed to its ink; and every
  pivot on its row's ground, worked out again from the boxes (or centred, on an
  effects row).

Lightbox does not stop at its first try. While a check fails it cuts again with
other settings — a higher noise floor when a faint halo joins two figures, a
wider gap when a figure's pieces are left loose, or keeping a detached spark or
slash apart from the figure beside it — and keeps the first cut that passes
every check. The window says which it settled on. When nothing passes, it shows
the closest and the button stays off.

**Write slicing** puts the boxes and pivots into the sheet's `.meta` — the one
Unity file Lightbox writes, and only the slicing part of it: the sheet becomes
a *Multiple* sprite texture, its sprite list and the table Unity finds sprites
by are replaced, and every other setting (compression, filtering, platform
overrides) is left exactly as Unity wrote it. The old `.meta` is copied to
Lightbox's own folder first, and the window says where.

**A sheet that is already sliced keeps its sprites' identities.** A clip points
at a sprite, not at a place on the sheet, so each new box takes the name and
identity of the old sprite it covers most — when the two share more than half
of the larger. A clip that showed a figure still shows that figure, now cut
better; on such a sheet the names are no longer in reading order. Everything
the write takes away is listed in amber before you press it: old sprites no new
box covers (a clip that shows one loses that frame), any 9-slice borders,
custom outlines, physics shapes or skinning rig the old sprites had (they are
reset to Unity's defaults), and a texture that was not imported as a sprite
becoming one. Nothing is written if the picture or its `.meta` changed since the
preview — Unity reimporting, say — and the texture must have been imported by
Unity once, so that it has a `.meta` at all. **Enter** does not write; only the
button does.

A sheet with no real transparency — a checkerboard painted into the picture, or
figures on a white page — is refused: nothing on it says where one sprite ends
and the next begins. The command has no key by default (*File* in **Edit ▸
Configure ▸ Shortcuts**).

### Starting a clip empty

A new animation does not need a sheet first. With a game linked, **File ▸ New
game clip…** asks for:

- **Folder** — one under the game's `Assets` that already exists (type it, as
  `Assets/Hero`, or **Browse…**).
- **Name** — names both files, `Walk.png` and `Walk.anim`.
- **Cell width and height** — every frame's size in the sheet. The document is
  this size.
- **Frame rate**, and whether it **loops**.
- **Pivot** — *Feet* for a character standing on the ground, *Centre* for an
  effect.

The window says which four files it will make: the sheet, the clip and their
`.meta` files. It refuses a name that is already there, so it never replaces
anything. **Create** makes them and opens a document with one empty drawing on
its **Drawing** layer. There is no placeholder, since the game has nothing to
show yet. In Unity the clip appears at once, empty, ready to put on an Animator.

Draw your frames as usual, on new drawings and holds, then **File ▸ Write back
to game…**. Each drawing that has no sprite yet is listed as a *New sprite*. On
**Write back** it is added to the sheet, with its own rectangle, its pivot and a
name in the `.meta` (`Walk_0`, `Walk_1`, …). The clip gets a key for every
drawing, holds included. Unity shows the grown clip when you switch back to it.
Things to know:

- **Nothing already in the sheet moves.** A frame keeps its sprite, its
  rectangle and its identity however much the sheet grows. A prefab or clip that
  points at `Walk_0` still finds it. The sheet fills one row first, as many
  cells as fit in 2048 pixels, then grows a row **on top**. Unity measures from
  the bottom, and that is the only way to grow without moving anything. In an
  image viewer a long sheet therefore reads from the bottom row up.
- **Redrawing a frame** that already has a sprite rewrites its cell, as for any
  clip. **Deleting a drawing** removes its key, but its sprite stays in the
  sheet, because something in the game may still use it.
- **What you set in Unity stays.** A physics shape, a 9-slice border, an
  outline or a rig you give a sprite in Unity's Sprite Editor comes through
  every later write-back untouched.
- **Unity's import settings for the sheet matter.** If its Max Size is smaller
  than the sheet would grow to, or it is set to rescale to a power of two,
  nothing is written. The window says which setting to change.
- **An empty drawing** becomes a blank key, a frame where nothing shows, not a
  sprite.
- **Changed in Unity?** If a sprite was added to the sheet in Unity after the
  preview, nothing is written. Preview again.
- **Keep the document.** The grid lives on it. A clip reopened from the **Game
  clips** panel opens as an ordinary clip: you can redraw and retime it, but new
  drawings are not added to it.
- **Agents** can draw on the clip and preview the write-back
  (`preview_write_back` marks each new sprite), but cannot create a clip or
  write. Both are yours. The command has no key by default (*File* in **Edit ▸
  Configure ▸ Shortcuts**).

## Exporting the rig — DragonBones

The **Rig + DragonBones** format exports the skeleton and its motion as a
DragonBones skeleton file (`<name>_ske.json`) plus Lightbox's own
`<name>_rig.json` — the source of truth the conversion came from. Use it for
engines with an existing DragonBones importer (Unity, and others); pair it
with a sprite-sheet export for the pixels. One document per file: a skeleton
file is one rig's motion. A document with no rig is refused with a sentence
saying so.

DragonBones is a published, BSD-licensed format. Lightbox will never write
Spine's or Live2D's formats — their licences are the reason, and it is a
deliberate wall rather than a gap.

**For Unreal** you get the sheet, the sidecar and `lightbox_import.py`. Put them
anywhere under the project's `Content` folder, enable the **Python Editor Script
Plugin** and **Paper2D**, then run the script from **Tools ▸ Execute Python
Script…**. It imports the sheet as a texture, makes one Paper Sprite per frame
and one Flipbook per tag, and tells you in the Output Log what it built.

Three things worth knowing, and the first will bite you if you skip it:

- **The canvas height is in metres, and that matters more for Unreal.** An Unreal
  world unit is a *centimetre* where Unity's is a metre, so the same number means
  two very different sizes. Lightbox does that conversion for you — which is why
  the field says metres — but it means a figure you copied from a Unity project's
  pixels-per-unit will not do.
- **If the script cannot set something, it says so.** Paper2D's scripting surface
  is officially experimental and property names have moved between engine
  versions. Rather than quietly producing a sprite with nothing in it, the script
  collects everything it failed to set and finishes with an error naming each one.
  If you see that, the assets are incomplete — check your engine version before
  using them.
- **Asset names are cleaned up.** Unreal will not accept spaces or brackets in an
  asset name, so `Hero sheet (v2).png` becomes `Hero_sheet_v2`, with sprites
  numbered after it and one flipbook per tag. Two tags with the same name get
  numbered rather than overwriting each other.

Mipmaps are turned off and filtering set to nearest, because a mipmap on an atlas
averages across the edges of your sprites and puts a sliver of the neighbour on
each one. Lightbox writes no `.uasset` — it cannot, they are binary, which is why
this is a script rather than a file.

**For GameMaker** there is nothing to run. GameMaker slices a strip whose filename
ends in `_strip8` into eight frames on import, so that is what you get: **one
strip per animation**, named for it. Drag `Knight_run_cycle_strip4.png` into the
IDE and you have a four-frame sprite called `Knight_run_cycle`. Tags become
separate files, because a GameMaker sprite holds one animation and not a list of
them; a document with no tags is a single strip.

Set the sprite's speed to the fps in the sidecar and make sure the editor's units
are **Frames per second** — it offers frames-per-game-frame too, and the same
number means something different under each. `image_speed` multiplies that and
starts at 1, so nothing else needs setting. Holds need no special handling: a
drawing held on 2s is two identical frames in the strip, which is how a strip says
"hold".

Two things this target decides for you rather than asks:

- **Packing, columns and padding disappear from the dialog**, because GameMaker
  works out a frame's width by dividing the image's width by the number in the
  filename. One pixel of gutter or a packed layout and every frame comes out
  sliced through the middle. A per-frame trim is refused for the same reason and
  the export tells you it did.
- **What GameMaker cannot do, the export says out loud.** A sprite has one speed,
  no reverse and no ping-pong — so a ping-pong tag or a tag you marked as
  not-looping is reported in the status line, with what to do about it in code,
  rather than exported as though it worked.

No `.yy` files are written. They are JSON and writable in principle, but the
schema moves between releases and carries IDs the IDE expects to own, so a file
written for the wrong version gives you a project that will not open. The strip
convention is a naming rule instead, and naming rules do not go out of date.

## Leaving the background out

A background you added so you could see the line should not end up in a sprite
sheet. Three modes, and the sheet says which layers it left out and why — nothing
disappears silently:

| Mode | What goes |
| --- | --- |
| **Paper only** | The document's Background layer. This is the default and always has been. |
| **Detected** | Also any layer that covers the whole canvas on **every** drawing it shows. |
| **Everything** | Nothing. For the asset whose background *is* the point — a backdrop, a sky, a tiling floor. |

Detection reads **pixels, not names**. A layer called "grey" that floods the
canvas is caught; a layer called "Background sketch" with a drawing on it is not,
because a rule that removed a layer on the strength of its name would eventually
ship a sheet with your artwork quietly missing. Names still get a mention: a kept
layer whose name reads like a background is reported as worth a look.

"Every drawing" is the part that matters. A layer that goes full-bleed for two
frames is a flash, not a background, and stays in.

Any layer can override the mode. Right-click it in the Layers docker, **In
exports**:

- **Decide automatically** — the default; the export's mode decides.
- **Never export this layer** — the reference photo, the colour check, the note
  to self. Left out of every export, in every mode.
- **Always export this layer** — keeps a full-canvas fill in when detection is
  on, which is how a backdrop gets exported without turning detection off for
  the whole document.

It is one undo step, and it marks the document changed: what leaves the app is
part of the document, not a preference.

*Per-folder defaults — characters never need a background, environments might —
arrive with the project asset folders. Today the choice is per export, with the
per-layer override above.*

**Stray strokes are not solved by this**, and honestly cannot be: a mark on the
wrong layer is a drawing, and nothing can tell it from one you meant. What the
export does give you is the report — every omitted layer named, so the sheet you
get is one you can account for.

## What the sidecar carries besides the frames

The `.json` written beside a sheet is the contract with your engine, and it holds
more than rectangles. Everything positional in it is measured **inside the
frame's own cell**, so tightening the trim can never move a pivot, an attachment
point or a collider:

| In the file | What it is |
| --- | --- |
| `pivot` | Where the drawing is anchored, per cell. |
| `anchors` | Named attachment points — a hand, a muzzle, a hardpoint. An anchor you have aimed also carries an `angle`, in degrees, so the sword can turn with the hand; one you have not carries no angle key at all. |
| `shapes` | Collision rectangles, each with a role: `hurtbox`, `hitbox` or `physics`. |
| `frameTags` | Your tags, as clips, with direction and a loop flag. |
| `events` | Only the markers you ticked as engine events. |

A collision rectangle exists **only on the frames you put it on**, and that is
how a hitbox becomes active for part of a swing: place it across the contact
frames and nowhere else. There is no separate on/off switch to keep in step,
so re-timing the animation moves the active frames with the drawings.

For Unity the same rectangles also arrive as a collider's `offset` and `size`, in
world units and measured from the sprite's pivot — the two numbers a
`BoxCollider2D` takes. The importer hands them to you rather than attaching them:
a sprite is an asset and a collider is a component, so there is nothing on the
sliced sprite to set. Filter on the role to decide which layer each one belongs
on.

#### Placing them: the rig overlay

Turn it on with **View ▸ Rig ▸ Edit anchors and hitboxes**, or **Ctrl+K**. It is
a mode rather than a held key: while it is on, dragging on the canvas moves rig
marks instead of drawing, so you cannot lay down half a stroke while reaching for
a socket. Turn it off and the overlay goes away completely — nothing sits over the
drawing when you are not editing the rig.

The same submenu adds a mark in the middle of the canvas — **Add anchor** or
**Add collision shape** — and deletes the selected one. Both arrive draggable.

Sockets and collision rectangles are placed on the canvas, with one set of
gestures for both — an anchor is a point and a shape is a rectangle, and the
overlay treats a point as a rectangle with no size.

Anchors draw as crosses and shapes as rectangles, in the same thin cyan as the
rest of the canvas's handles, so the two kinds are told apart by shape; the
selected one is drawn heavier, with a dark edge, and a selected shape gets a
square grip at each corner. An anchor inside a shape is
drawn on top of it, which matches what a click picks up.

- **Click** a mark to select it. A selected rectangle grows corner handles.
- **Drag** the body to move; drag a corner to resize. The opposite corner stays
  exactly where it is, and dragging past it flips the rectangle rather than
  turning it inside out. Marks follow the pointer as you drag, so you place them
  by eye rather than by letting go and looking.
- **Several at once**: select marks with the Select tool and the Move tool drags
  the whole group together, as one undo step. Anchors and hitboxes are selected
  separately — picking a rectangle drops the sockets — because they are two
  different jobs and a drag that moved both would be one you did not mean.
- **Push across** copies the selected mark's geometry over a range of frames —
  place a physics body once and send it down the whole cycle instead of dragging
  it twenty-four times.
- **Clear here** takes the mark off this drawing but keeps it declared. That is
  how a hitbox stops being active partway through a swing: it exists on the
  frames that connect and nowhere else.
- **Delete** removes the declaration and every placement of it.
- **Aim an anchor** by dragging its **stalk** — select the anchor and a short
  stub appears; drag its tip and the anchor points wherever you leave it, per
  drawing, so a hand can turn through a swing. An aimed anchor shows its stalk
  on every frame without being selected. The direction is measured in degrees
  and rides along with the position — moving the anchor, pushing it across a
  range and re-timing the animation all keep the aim. **Clear direction here**
  (same submenu) takes the aim off this drawing and leaves the anchor where it
  is; an anchor you never aim exports and saves exactly as it always did.

Everything is one undo step, and **edits land on the drawing rather than on the
frame number.** Drag a socket while parked on a held frame and it moves the
drawing being held — the hold stays a hold. Re-time the sequence afterwards and
every mark travels with its own drawing.

**Transforming a drawing takes its marks along.** Move, scale or rotate a whole
drawing — Ctrl+T, the Move tool, every frame of a layer, a ramp — and its
sockets go exactly where the drawing goes, an aimed socket turning with it, and
its collision rectangles scale and move with it. A rectangle cannot turn, so
under a rotation it becomes the upright rectangle around where its corners went,
a little larger than before; the status line says so when it happens, so check
the hurtboxes. A transform limited to a selection moves lines, not the drawing,
and leaves the marks where they are. A held frame that becomes a drawing of its
own — transformed there, or drawn on with *Start from a copy* — keeps the
sockets and rectangles it was showing through the hold.

Handles stay the same size to your hand at every zoom, and an anchor has a
slightly larger catch radius than a corner, because a point has no body to grab.

A sprite sheet is laid out as a **uniform grid** by default, because equal cells
are what consistent trimmed bounds produce anyway and every engine importer reads
a grid. There is also a **packed** layout that gives each frame its own size and
fits them together — on ragged frames it is around a fifth smaller, measured. It
is only readable through the sidecar's per-frame rectangles, so a packed sheet
reports no grid at all rather than a column count that would look right and be
wrong.

**Export document** is the escape hatch that matters. Inside a project, a
document refers to shared resources by id, so a lone file is no longer
self-contained. Export inlines them, and the exported file renders identically
with the project gone — which is checked by comparing pixels, not shapes.
