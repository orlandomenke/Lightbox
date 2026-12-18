# Linking a Unity project — open a game's clips, redraw them, write them back

Status: **built** — steps 1–5: read, open, write-back core, the dialog, the project link and clips docker, and the MCP tools (`list_game_clips`, `open_game_clip`, `preview_write_back`), and timing write-back (Q311 stage 1, *Writing timing back*). Decisions: Q300, Q301, Q311. Pillar 5 (one-click export to
game engines) gains its first *inbound* half.

## The job

An artist has a Unity game whose characters run on placeholder animation —
generated sheets, or early drawings — and wants to replace it with their own,
clip by clip, without leaving the game in a broken state at any point. Today
that means: find the sheet, cut it into frames by hand, import them, draw,
export a sheet, copy it over the old one, and hope the slicing still matches.
Every step is a place for a frame to land in the wrong cell.

The link makes it four actions: **pick the clips, draw, check, write back.**

## What is actually on disk (surveyed 2026-11-27 in a real game project)

Two shapes, and the design has to treat the second as the normal case:

1. **Generated sheets.** A PNG on a regular grid, a `.json` sidecar (`clip`,
   `fps`, `frames`, `cellPx`, `columns`, `rows`, `loop`, `pivotY`,
   `pixelsPerUnit`) and a sprite-swap `.anim`. One sheet, one clip, equal cells.
   A project-side `AssetPostprocessor` re-slices from the sidecar with
   **stable sprite ids**, so a same-named PNG written over the old one keeps
   every clip reference intact.
2. **Hand-sliced shared atlases.** A dozen of one character's clips point into **one**
   atlas of a few dozen sprites whose cells are hand-cut and all different sizes
   (≈600–800 px, not a grid). A clip uses a handful of those sprites; other
   clips use the rest. One clip mixes two sheets (the character and a swoosh
   effect, on two renderer paths).

And a third the owner named that the project does not have yet:

3. **Single-sprite PNGs** — one file per frame, a clip pointing at many guids.

So "a clip" is: an ordered list of *(time, sprite reference)* keys per renderer
path, and a sprite reference is *(texture guid, sprite fileID)* resolved through
that texture's `.meta` to a **rect and a pivot**. The `.json` sidecar is a
convenience for shape 1, never the source of truth.

## Reading (Lightbox.Import, no Unity required)

- **`UnityProjectScanner`** walks `Assets/`, maps every `.meta` guid to its
  file, and lists every `.anim` with a `m_PPtrCurves` entry on `m_Sprite`.
  Grouping into characters is by folder, overridable per project (a character is
  "this folder and below"); it is a browsing aid and decides nothing.
- **`UnityAnimReader`** reads the sprite-swap curves: keys, `m_SampleRate`,
  loop flag, one track per renderer `path`. A clip with curves it does not
  understand (transform, float, events) is still opened; what was skipped is
  reported, never silently dropped — it is written back untouched because we
  never write the `.anim` at all.
- **`UnityTextureMeta`** reads `spriteMode`, the `spriteSheet.sprites` list
  (name, rect, alignment, pivot, `internalID`), `spritePixelsToUnits`.
  Single mode (shape 3) is one sprite covering the texture.
- A minimal YAML reader scoped to these two files — not a general Unity YAML
  parser. Unknown keys are ignored; a missing one we need is a refusal naming
  the file and key.

Timing becomes exposures: a key held for *n* frames at the document rate is a
cel exposed for *n*. The document rate is the clip's sample rate; a clip whose
key times are not on that grid (rare, but `.anim` allows it) is rounded to the
nearest frame and the import reports each one moved.

### Source of truth, and what a hostile file does (L1, S1, S8)

- **L1.** The format is learned from Unity's published manual (the YAML scene
  format, class ID reference, `TextureImporter`/`AnimationClip` serialization) and
  from text files the owner's own project produced. No Unity binary, DLL or
  package source is read or copied; the reader is written from those observations.
  Unity is named only to describe compatibility (L5).
- **S1.** Every file is read with a size cap (an `.anim` or `.meta` over 16 MB is
  refused by name), the YAML subset is line-based, follows no anchors, aliases or
  tags, caps block and flow nesting depth on every descent, and caps counts (keys per clip, sprites per
  texture, files per scan). Numbers that are not finite or rects with negative or
  absurd sizes are refusals. A malformed file is a `FormatException` naming the
  file and key; the scanner collects those per file and keeps going, so one broken
  clip never hides the rest. The scanner refuses a project whose `Assets` is itself a link, skips every
  directory and file link inside it, and reads each file through a bounded read
  that stops at the cap whatever the file's reported length says. Paths are
  checked as strings to stay under the root (`Inside`); links are not resolved,
  they are simply never followed, which is what keeps the scan inside the folder.
  Key times and rates are bounded but can still describe about a billion frames,
  so step 2 caps a clip's frame count before it allocates a frame per exposure.
- **S8.** Test fixtures are hand-written YAML made for this project, not copies
  of the game's files. The game's own art is never committed.

## Opening a clip as a document

- **Canvas**: the union of every frame's rect after aligning them **by pivot**,
  plus a margin. Cells of different sizes therefore line up the way they play in
  game — feet on the same line — which is what makes onion skin and tracing
  meaningful. The per-frame placement (cell rect → canvas offset) is stored on
  the document's link record so write-back can invert it exactly.
- **Layers**:
  - `Placeholder` — the sprite pixels as a raster baseline (pixels, not
    strokes: invariant 1 is unaffected, it is the same route PSD import uses),
    **locked, dimmed, and pinned out of export.** A layer per renderer path if
    the clip has more than one (`Placeholder · Swoosh`).
  - `Drawing` — empty, above it, where the artist works. More layers are added
    as usual; every unpinned layer is part of the write-back.
- **Several clips at once**: each selected clip opens as its own document in
  the project, named after the clip. One clip per document keeps write-back
  one-to-one and lets clips that share an atlas be finished one at a time.

**Built 2026-11-27 (step 2): `UnityClipImport.Open`.** What the build settled
that the plan above did not:

- **Offsets are whole pixels, and a half-pixel pivot rounds down.** A fractional
  offset would resample the art on the way in and again on the way out. A
  centred pivot on an odd-width cell sits on a pixel's middle (10.5 of 21);
  rounding it up put that cell's feet a pixel left of every even-width cell's —
  found by the alignment test, not by reading. Rounding halves down
  (`PivotPixel`) keeps them on one pixel. The record holds the offset actually
  used, so write-back inverts what was done rather than recomputing it.
- **An atlas is read a row at a time, and only as far down as its lowest
  needed cell**, keeping just the cells' spans — by Lightbox's own reader
  (`PngRows`, Q301), because the SkiaSharp build it ships cannot decode a PNG by
  rows (`StartScanlineDecode` is unimplemented; the first cut assumed it worked,
  and every atlas was silently decoded whole until review measured it). One real
  character atlas is 12 288 × 5 120: a quarter of a gigabyte whole, one 48 KB row
  this way. The reader takes 8-bit RGB/RGBA non-interlaced PNGs, checks every
  chunk's CRC (including the one reading stopped in), and inflates no further
  than the rows asked for. Any other PNG is decoded whole by Skia under a
  64-megapixel budget; its frames open but carry **no pixel hash**, so step 3
  will not rewrite them — Skia keeps only the high byte of a 16-bit PNG, and a
  hash of that would miss an edit to the low one.
- **The drawing layer is timed like the first renderer**: a new empty drawing
  wherever the placeholder shows a new sprite, holds between. Write-back then
  has an unambiguous drawing for every exposure.
- **A blank key is an empty drawing, not a hold**; a clip that starts late gets
  an empty first frame. A sprite shown twice is encoded once and shared.
- **Refusals, each before the cost it prevents.** The canvas and the cells'
  total size are computed from the slicing alone, in 64-bit arithmetic with
  every pivot bounded, before a pixel is decoded (review found a pivot of 1e9
  wrapping a 32-bit canvas bound into a plausible wrong document, and an 8 000 px
  cell decoded in full before the canvas refusal). Refused: more than 5 000
  frames, a pivot more than a canvas outside its cell, a canvas over 8 192 a
  side, cells totalling more than 64 megapixels, a texture whose size no longer
  matches its slicing, a texture that became a link, a clip none of whose
  sprites can be found. A clip with *some* missing sprites opens, those frames
  blank, and says which. Every failure is a `FormatException` with the reason,
  a texture deleted or locked since the scan included.
- **Resizing or cropping the canvas leaves the record alone, on purpose**
  (`ImageResizeTests` classifies `Doc.GameSource` and says why): a game's cell
  is a fixed size, so a scaled frame cannot go back into it, and write-back
  refuses a canvas that no longer matches its recorded size rather than landing
  every frame shifted. Growing the canvas around a character that needs more
  room is a fair wish; it would shift the offsets with the anchor, and is left
  until someone asks.
- **A renderer whose keys stop early stops showing there** (an empty drawing at
  its end) rather than holding past what its record says.
- **The placeholder is not byte-exact at soft edges** — it is stored
  premultiplied, like every layer — and nothing reads it back: write-back works
  from the file and the hash.
- **More than one renderer** gets a placeholder layer each, all at the same
  pivot, with a note: where a child renderer sits is in the prefab, which this
  does not read.
- **Old files (W2, W8):** `Doc.GameSource` is null and absent on every document
  not opened from a clip, so an older file loads and saves byte-for-byte as
  before; a committed fixture (`game-source-v1.lightbox.json`) guards the
  record's shape and that keys from a newer build survive (Q230). Nothing is
  migrated (W5 does not apply). The import only reads the game project (W6).
- **Measured on a real game project (Release):** all 64 sprite clips open in
  0.1–6 s each, almost all of it encoding the placeholder frames (about 18 ms a
  frame; a 119-frame clip is the slowest). Reading the largest atlas, all
  12 288 × 5 120 of it, takes 0.54 s against Skia's 0.32 s whole decode. Contact sheets of
  three characters were checked by eye: feet stay on the pivot line.

## The link record

On the **project** manifest, absent until set (optional-settings rule) — and,
since Q302, the engine only; the folder is in each artist's own settings:

```json
"gameLink": { "engine": "unity" }
```

On each **document** opened from it, also absent otherwise:

```json
"gameSource": {
  "clip": "Assets/Animation/Hero/Run.anim",
  "tracks": [{ "path": "", "frames": [
    { "texture": "<guid>", "sprite": <internalID>, "name": "Hero_run1",
      "rect": [x, y, w, h], "pivot": [px, py], "canvasOffset": [ox, oy],
      "sourceHash": "<sha256 of the cell's pixels at import>" } ] }]
}
```

`sourceHash` is how write-back knows the game file changed underneath us (the
artist edited it in Unity, or another document wrote the same atlas) and stops
rather than overwriting someone else's work.

The document stores game-project-relative paths only, so it survives the game
moving and works on every machine once each artist has linked their own copy.

## Writing back — the part that must not go wrong

The owner's condition (Q300): on a shared sheet, each frame must overwrite
**exactly its own sprite and nothing else**, with visual checks.

1. **Render** each frame's unpinned layers at 1:1, cut out the cell rect at the
   stored canvas offset. Ink outside the rect is **not** silently clipped: the
   frame is flagged (*"Hero_run2 draws 14 px past its cell on the left"*) and the
   artist chooses to clip, or to grow the cell (only possible for a single-sprite
   PNG or a grid sheet with a sidecar; on a hand-sliced atlas growing would
   overlap a neighbour, so it is refused with the neighbour's name).
2. **Check freshness**: re-hash each target cell in the file on disk against
   `sourceHash`. Any mismatch stops the whole write and names the cells.
3. **Compose** the new texture in memory: start from the file's current bytes,
   clear each target rect to transparent (on a sheet with no real
   transparency, to its background colour, below), paint the new cell. A sprite used by
   **another clip too** is listed in the dialog (*"also used by Dash"*) — the
   write is still correct, but the artist should know they are changing two clips.
4. **Prove it**: diff the composed texture against the original. Every pixel
   outside the union of target rects must be byte-identical; anything else
   aborts. This is the automatic half of the visual check, and it is the one
   that catches a wrong rect, a flipped Y (Unity's rects are bottom-left —
   `UnityConvert` already owns that conversion and its tests), or an off-by-one
   on a neighbour.
5. **Show it**: the write-back dialog shows, per frame, *placeholder | new |
   game cell after write* side by side, plus the whole atlas with the touched
   rects outlined. This is the human half. Nothing is written until confirmed.
6. **Write** atomically (temp file + replace), keeping the PNG's size, bit
   depth and colour type. The `.meta` and `.anim` are **never touched** (the
   `.anim`'s sprite keys are, since Q311, when the timing changed; see *Writing
   timing back*): sprite
   names, ids, rects and pivots stay, which is why the clip, controller and
   prefabs need nothing. A Unity Editor open on the game refreshes at once
   (*Refreshing the open Editor*, Q321); otherwise Unity reimports on focus.
7. **Re-hash** and update `sourceHash`, so the next write-back is checked against
   what we wrote.

Single-sprite PNGs (shape 3) are the same path with a rect equal to the image.

**Built 2026-11-30 (step 3): `GameLinkWriteBack.Plan` and `.Write`.** What the
build settled that the plan above did not:

- **Preview and write are two calls, and the write re-checks.** `Plan` reads
  and renders and writes nothing — it is what the dialog (step 4) and
  `preview_write_back` will show. `Write` writes exactly what the plan showed,
  so a drawing changed after the preview needs a new preview; but the cells'
  hashes are taken again as the atlas streams through, and the slicing is read
  again from a fresh scan (a re-slice leaves the old cell's pixels alone, so the
  hash cannot see it), so a game file or `.meta` changed after the preview still
  stops it.
- **The record is the document's, so nothing in it is followed.** The texture
  is the one the project's guid map names today; a record naming another path
  is stale, not a destination. The cell must still be sliced exactly where it
  was, and a cell overlapping **another sprite's slice** stops the write naming
  that sprite — the owner's condition read literally, since writing the overlap
  would change the neighbour. A texture whose `.meta` has a sprite the reader
  could not use is refused too: that sprite is invisible to the overlap check.
- **A frame with nothing drawn is left alone**, not cleared. Write-back on a
  half-redrawn clip keeps the game's own sprites for the rest, which is what
  keeps the game playable at every step.
- **A sprite shown at two exposures** is written once if both drawings are
  identical and stops the write if they differ: one cell holds one drawing.
- **Growing a cell is not built.** Ink past a cell is reported per side
  (*"draws 14 px past its cell on the left"*) and stops the write unless the
  artist chooses to clip. Growing needs the `.meta` written, which this never does.
- **The atlas is streamed, never held**: read by `PngRows`, written by
  Lightbox's own `PngRowWriter` (8-bit, adaptive filters, RGBA or RGB). Of the chunks
  ahead of the image data, the known colour and physical ones and unknown ones
  marked safe to copy are carried over (PNG spec 14.2); the rest describe the
  old image data — an APNG's animation control, say — and are dropped. Text
  chunks after the image data are not carried over; Unity does not read them.
- **A sheet with no real transparency keeps its background (Q312).** "No real
  transparency" means an RGB file, or an RGBA file in which every alpha is 255.
  On such a sheet a cleared cell would be wrong: a hole in an RGB file cannot be
  stored at all, and in an RGBA file it is a see-through patch in a sheet the
  game shows as opaque. So the plan reads the background colour off the sheet's
  edge: every pixel of the first and last rows and columns that lies outside
  every sprite's slice must agree within 6 per channel (the slicer's own
  tolerance), and the first one is used. The slicer reads four corners; a
  painted checkerboard can put the same square on all four corners, never on its
  whole edge. Slices are left out because a sprite may touch the edge and a
  write-back may have inked it: the adversary found a second write-back refused
  as a "checkerboard" by ink the first had put on a corner. Only when slices
  cover the whole edge (a grid cut to the edges) do the four corners decide, and
  then a corner inked by a write does stop the next one. Each Ready cell's pixels are then laid on that
  colour (unpremultiplied *over*, alpha 255), and the result is what is hashed,
  pictured, proved and recorded. An RGB file is written back as colour type 2,
  so `sBIT` and its other chunks still describe it. The plan carries the colour
  per texture (`GameWriteBackPlan.Backgrounds`), the dialog and
  `preview_write_back` (`laidOnBackground`) say it, and `Stage` reads the
  colour again from the rows it rewrites. A sheet repainted after the preview,
  with its cells untouched so their hashes still match, stops the write.
  - **One translucent pixel anywhere** counts as real transparency, and the
    sheet is written exactly as drawn, as before. Judging this needs every row,
    so the plan reads the whole sheet, not only down to the lowest cell.
  - **A redraw with no see-through pixel needs no background**: it lands the
    same whatever surrounds it, so it is written on any opaque sheet, an RGB
    one included, and only a redraw that is laid on something depends on the
    colour staying put between preview and write.
  - **An edge that is not one colour is refused**, with the colours named, and the
    reason says to re-export it with an alpha channel. On real data this is not
    a corner case. All three downloaded sheets without transparency had a
    checkerboard painted into the pixels (the run cycle's "white" is a 20 px
    checker of `#ffffff` and `#eeeeee`). Repainting the checker under a redraw
    was considered and deferred (Q313). Q314 replaced it with the cleanup below.
- **A painted checkerboard can be made really transparent (Q314)**:
  `GameLinkWriteBack.PlanCleanup` and `Clean`, offered in the dialog beside the
  refusal (`GameWriteBackPlan.MixedBackground` lists the sheets).
  - **Recognising it.** `SheetChecker` reads the sheet's four edges. Its two
    commonest colours must cover three quarters of them, each at least a
    sixth, and must alternate (at least six changes, on two edges or more).
    The alternation tells a checker from a sheet split into sky and ground,
    whose lower half is art.
  - **Which pixels go.** A pixel is checker when its colour lies within 12 of
    the line between the two squares. That line runs 35% of their gap past each
    end, because a JPEG-derived checker rings at every square's edge: on 04.png
    the ringing was 4% of the background, left as specks when the line stopped
    at the squares. Only checker pixels joined to the edge through other
    checker pixels are keyed (a scanline flood over a bit mask), so a white
    highlight inside a figure stays.
  - **No square size is fitted.** Colour alone, plus joining the edge, takes
    the blended seams and the ringing that a fitted pattern would have to model.
  - **Its own step and its own proof.** It changes pixels outside every cell,
    so it is never part of a write-back. The artist sees the cleaned sheet
    first, and the file must hash the same at the write as at the preview.
    The staged file is decoded beside the original. Every pixel must be
    byte-identical, or have been opaque checker colour and now be all zero.
    The count must equal the preview's. Then come the backup and the rename,
    as for a write-back.
  - **An RGB sheet comes out RGBA.** That is the only way a PNG holds
    transparency. `sBIT` is dropped, because it describes the old colour type.
  - **The record follows.** The cleanup changes the checker inside every cell,
    so each recorded cell hash that matched the file before moves to the
    cleaned pixels. The next write-back is checked against the cleaned sheet
    rather than calling every cell stale.
  - **On the real sheets:** the run cycle and 04.png come out clean apart from
    checker enclosed between legs. The explosion keeps the checker inside its
    glow, which was painted over the pattern and tinted it; the preview shows
    that, and nothing can key it.
- **The proof decodes the written file**, through the reader rather than the
  writer, beside the original — so it checks the encoder as well as the rects.
  `AWrongRectIsCaughtByTheProofAndNothingIsWritten` paints one pixel to the
  right and must abort with the project byte-for-byte unchanged.
- **Every texture is staged and proved before any is replaced**; each is then
  copied outside the project (Lightbox's own data folder, so Unity never imports
  a backup — a new folder per write, so a second write-back can never replace
  the first one's copy of the true original) and replaced by a rename. Two
  renames are not one: if a later one is refused (the file held open), the
  record is updated for each texture as it landed and the error names them
  (`GameWriteBackException.Replaced`), so the next write-back is not mistaken
  about the artist's own write. The staging file starts with a dot, which
  Unity ignores, and is deleted on every path out.
- **The record follows the file**: each written sprite's hash is updated on
  every exposure that shows it, so the next write-back is checked against what
  was written, and a second document still holding the old hash is stopped.
  The update is to the document in memory: **step 4 must mark it changed**, or
  closing without saving leaves every written sprite looking stale next time.

**Built 2026-11-30 (step 4): `GameWriteBackDialog`.** What the build settled:

- **Two pictures per sprite, not three.** The plan asked for *placeholder |
  new | game cell after write*; the third is the second by construction, since
  the write refuses unless the file decodes to exactly the new cell. The first
  is the cell as the game file holds it *now* — read from the file, not the
  placeholder layer, which is premultiplied and was read when the clip opened.
- **The game project's folder is asked for**, and remembered for the session,
  until step 5's `gameLink` gives it a home on the project. A folder that is not
  a Unity project, or has no such clip, is said so by name.
- **Previews never write.** The folder, the clip box and opening the window all
  re-plan; only **Write back** writes, and it writes what was shown. A newer
  preview always wins over a slower older one.
- **No key by default** (`file.writeBackToGame`): it writes into another
  program's files and should be reached on purpose; Ctrl+Shift+W stays a
  suggestion in the editor.
- **A write marks the tab changed**, so the record's new hashes are saved; a
  part-way write that replaced anything does too.

**Built 2026-11-30 (step 5a): `GameLink` and the game clips docker.** What
the build settled:

- **The folder is not in the project (Q302).** The plan stored the root on the
  manifest "as given"; the sensitivity review showed what that costs — a shared
  or committed project publishes the artist's account and folder layout, and a
  project someone sends can name any folder, a network share included. So the
  folder lives in the artist's own settings (`AppSettings.GameLinks`, by project
  id); the manifest's `gameLink` says only that the project draws for a Unity
  game, absent until linked, and a project from another machine asks for the
  game here.
- **Local folders only (Q303).** `GameFolder.Problem` refuses UNC, device and
  network-drive paths from the string alone, before anything looks at the
  folder: on Windows merely asking whether `\\host\share` exists sends the
  artist's credentials to that host.
- **The link is reachable without a project.** Without one it lasts the session.
  A project's link never leaks into the session or into another project.
- **Linking saves nothing.** The settings are written; the project is only
  marked changed for its `gameLink` marker, so a link never commits unsaved
  documents. Rescan and the docker being shown read the link and never change it.
- **Unknown project keys survive (Q304)**: the manifest now carries keys a newer
  build wrote, as documents do, so an older build's save keeps the marker.
- **No thumbnail strip yet.** The design listed one per clip; it means decoding
  every clip's first sprite out of its atlas, which is a cost worth measuring on
  a real project before paying it in a docker. Each row says its length, rate
  and which clips share its sprites.
- **The docker reads the game when it is shown**, and again when the link names
  another folder (a project opened since); **Rescan** is the manual way.
- **MCP is its own branch.** It touches the agent surface, which charter gate
  G12 sends to the ai-engineer and art-director pair, and the docker does not
  depend on it.

**Built 2026-11-30 (step 5b): the MCP tools.** Three ops on the app side
(`IpcDocumentApi.GameLink.cs`), three tools on the server side.

- **No folder argument (S2).** The game is the link the artist made in the
  docker; with none, the tools say where to make it. A clip is named by its
  path inside the game and **matched against the scan's list**, never resolved
  as a path — `../`, a drive path, a share or a PNG are simply not on the list.
- **Named, not located.** The game's folder is under the artist's user
  directory and an agent's replies go to a model provider, so the folder is
  taken out of every string that leaves: the list carries the game's folder
  *name*, and messages from the scan, the import and the plan are scrubbed —
  of the link as the request found it, since the link is per project and the
  artist may open another one while a plan is under way.
- **The preview is the dialog's plan**, the same `GameLinkWriteBack.Plan` over
  the same `FolderProblem` check (moved out of the dialog to be shared), and a
  picture: one row per written or blocking sprite, game cell left, new cell
  right, on a checkerboard; small cells enlarged by whole pixels so pixel art
  stays crisp; cells within twice each other's size share one scale, so a
  redraw that grew shows as bigger; the pivot is marked on both sides, so a
  foot that slid shows. A blocked sprite pictures the artist's redraw
  (`GameWriteBackCell.Drawn`), not the game's cell twice, and blocking rows
  come first. At most eleven rows — 1,504 pixels, under the long edge a
  client scales down to, past which the whole-pixel enlargement would be
  resampled away; the report lists every sprite. The preview plans a copy of
  the document taken on the UI thread, so drawing on during it cannot tear
  it. The picture
  travels once, as the image block — the text block has it removed, since its
  base64 as text would cost many times what the image does.
- **No write tool**, by test: no tool name contains *write* but the preview.
- **Off the UI thread.** The IPC door was synchronous on the UI thread; a scan
  of a real game there would freeze the app for an agent. `HandleAsync` lets
  these ops await the scan and the import on the pool, as the docker does;
  every other op answers through it unchanged. An agent's open holds the
  docker's one-at-a-time gate, so the two never pull the list from under each
  other.

## Writing timing back (Q311, stage 1)

Status: **built** 2026-12-02. This reverses the line that used to open *What
is deliberately not in this* ("Writing `.anim` files"), for timing only. Q311
ordered it: holds and order first, new frames last. Q315 makes growing a sheet
from empty the next step, so the `.anim` writer is a reusable piece
(`UnityAnimWriter`), not code inside write-back.

**Against the roadmap's engine rule.** The Godot exporter set the rule *we
write files and data; the engine's own API builds its asset*, because a text
format is not the same as a known one. This step breaks that rule on purpose.
Q311 chose rewriting the `.anim`'s keys, and there is no engine API to call:
the link writes files, and its one live call into Unity is a fixed menu
item, *Assets ▸ Refresh* (Q321), not an API that builds assets. What
keeps it honest is how little it claims to know. It never serializes a clip,
it only replaces three spans whose shape it checks before touching them, and
it refuses any other shape. The local Unity E2E then has real Unity reimport
the result and **play** it (`clip.SampleAnimation`, frame by frame), not
only read the curve back. If Unity ever stores the clip in a way this splice
cannot see, that test is where it shows.

**What it writes.** The sprite keys of the clip's one `m_Sprite` curve, and
nothing else. Each key's time and which *existing* sprite it references come
from the drawing layer's exposures. `m_StopTime` changes only when the clip's
length does. `pptrCurveMapping` (the binding constant's list of the curve's
key values, one per key in key order) is rewritten to match the keys, because
it describes them. Every other line of the file is copied as it was:
other curves, events, settings, `m_Bounds`, line endings, and the floats Unity
wrote. A clip whose timing did not change is not opened for writing at all,
so it stays byte-identical.

**How a drawing knows its sprite.** A re-time or a cel drag moves drawings
around the sheet, so the record cannot find a drawing by frame number (the
reason `Frame.Anchors` lives on the frame). Opening a clip now stores, on
each exposure's record, the id of the drawing-layer drawing made for it
(`GameSourceFrame.Drawing`). Write-back walks the drawing layer as it is now.
Each exposure's drawing is matched to a record by that id, which gives the
sprite. So:

- **A longer or shorter hold** moves the following key times and, if the clip's
  length changed, `m_StopTime`.
- **Two drawings swapped** swap the sprites their keys reference. The pixels
  follow the drawings: each sprite's cell is cut from wherever its drawing now
  sits, not from the frame the record first gave it. Without that, a swap
  would write each drawing into the other's cell.
- **A drawing deleted** removes its key. The sprite stays in the sheet,
  unreferenced, and the diff says it no longer shows.
- **A drawing shown again** (the same drawing at a second place, by
  reference) is a second key on the same sprite.
- **A drawing with no record** is a new frame. The clip has no sprite for it,
  so the timing is *not written — the clip has no sprite for it* (frame
  named), and is left as it is. The cells can still be written; only the
  timing waits for Q315. There is one exception: an **empty** drawing with no
  record before the first exposure, or after the last one, is what opening
  already puts there for a clip that starts late or a document that runs on.
  It marks where the clip starts or stops and never becomes a key.
- **A document opened before this** has no drawing ids, so its timing is never
  written. Its cells are cut at the record's frames as before, but only while
  the drawing layer's holds still match the record. Once they differ, those
  frames show other drawings, and a cell would be written with its
  neighbour's drawing. That was a latent fault before this change: the pixel
  proof cannot see it, because the wrong drawing lands exactly inside the
  right cell. So the whole plan is refused, with "reopen the clip to write it
  back". A swap that leaves the holds as they were cannot be seen without ids.
  That case remains, and only for clips opened by a build without timing
  write-back.

**Three-way, like the cells.** The record holds the timing as the clip was
opened (the base), the file holds what Unity has now (theirs), and the
drawing layer holds what the artist has now (ours). Comparisons are in frames,
on the clip's own sample-rate grid, through the same `UnityClipTiming` that
opening used. A key stored off the grid therefore does not count as a change
by itself. Opening rounds anything up to half a frame off, and keeps only the
later of two keys on one frame. Once any timing *does* change, though, every
key is written on the grid, which makes that rounding permanent. So when the
timing is Ready, the preview lists each such key ("rewriting the clip settles
the game's key at 0.2s is between frames; placed on frame 3"), instead of
moving it silently. The sensitivity review found this.

| ours vs base | theirs vs base | outcome |
| --- | --- | --- |
| same | any | nothing written; if theirs moved, a note says Unity's timing is kept |
| changed | same | **written** |
| changed | changed, equal to ours | nothing to write |
| changed | changed, differs | **Stale**: stops the whole write, as a stale cell does |

**Refused, as timing only (cells still go):** a clip driving more than one
renderer (only one has a drawing layer, and the clip's length is shared), and
a clip with any other object-reference curve (`pptrCurveMapping` is shared
between them and its order cannot be shown safe). Each says why in the
preview. The writer also refuses any layout it does not know rather than
splicing around it:
- a key list in flow style, or a value wrapped onto two lines;
- a mapping entry in block style;
- `m_PPtrCurves`, `pptrCurveMapping` or `m_StopTime` appearing twice, so a
  look-alike line planted elsewhere is never the one rewritten;
- a sprite key whose reference is not `type: 3` (a texture's sprite). Every
  key is written back as type 3, and the reader cannot see the type, so the
  read-back proof could not catch a change of meaning.

`UnityAnimWriterTests.ALayoutThisDoesNotKnowIsRefusedRatherThanSplicedAround`
and `GameLinkTimingHostileTests` pin these refusals. The second also covers a
record naming a clip the scan did not list (a climbing path, an absolute
path, a PNG, a clip in a folder Unity skips), a folder swapped for a
junction between preview and write, a clip grown past the cap after the
scan, and bytes that are not UTF-8. Each case asserts that nothing in the
project changed.

**What real Unity showed** (the local E2E, Unity 6000.5.9f1). After the rewrite and a
reimport, Unity *plays* the new timing frame by frame. `pptrCurveMapping` is
written to match the keys, so the run cannot tell whether Unity reads that
list or rebuilds it. Either way the clip that plays is right.

**The write.** The `.anim` joins the textures in the one transaction. It is
read under the same 16 MB cap as a scan. It is staged as
`.<name>.anim.lightbox-write` beside it (the leading dot keeps Unity off it),
and the bytes are checked against the hash taken at preview, so an edit
in Unity after the preview stops the write. It is then **proved**: the staged
file is read back by `UnityAnimReader` and must give exactly the planned
exposures, the same name, rate, loop flag, and the same list of everything
else the clip animates. That lines outside the rewritten spans are
byte-identical is the writer's construction (it splices; it never
re-serializes), and `UnityAnimWriterTests` pins it line by line. The write
does not diff the file again. The file must also be plain UTF-8 that
round-trips, or it is refused: re-encoding it would change lines the rewrite
never meant to touch. It is copied into the same per-write backup folder as the
textures and replaced by a rename, last, after the textures. If that rename
is refused, `GameWriteBackException.Replaced` names what landed, as before.
Once the clip lands, the record's exposures become the new timing, so the
next preview compares against what was written.

**The preview says what changed.** The plan carries a `GameTimingChange`:
status, reason, and one line per difference ("Hero_1 holds 3 frames instead
of 2", "exposure 3 shows Hero_3 instead of Hero_2", "the clip runs 7 frames
instead of 6"), plus both exposure lists. The dialog shows it above the
sprite rows. `preview_write_back` returns it as `timing`. Writing is still
only the dialog's button. A timing change alone is enough to enable it.

**Not changed by this:** the placeholder layer keeps the timing the clip was
opened with. It is reference, and locked. Retiming it to match would change
the document behind the artist's back. Events keep their times; if the clip
got shorter, an event past the new end is named in the notes. Unity keeps such
events, and they never fire.

## Save writes back (Q320)

**Built 2026-12-02.** The owner: "when we work this way write/back and save
should be the same command." On a document opened from a game clip, the
artist's **Save** and **Save as…** run, in order:

1. **The document.** It is saved first, so it is on disk whatever the game
   does. A cancelled picker, or a save the format refused, ends there: the game
   is not touched.
2. **The game** (`GameSaveWriteBack.Run`). The same plan the window shows is
   worked out, under the cover a document gets while it opens (Q229). The
   plan renders the live document on a worker and the scan takes seconds on a
   real game, so no stroke, tab switch or close may happen under it, and a
   second Save is refused rather than racing the first. Then one of four
   things happens, all read off that plan so Save and the window cannot
   disagree:
   - **Nothing.** Nothing differs from the game. A cell the game already holds
     byte for byte is not rewritten (`Changes`). Before that check, every Save
     after the first rewrote the atlas, Unity reimported it, and another backup
     copy was left behind.
   - **Status line only** (`NotWritten`, `CannotWrite`). A reason only linking
     the game, reopening the clip or redrawing can fix: no link, `Refused`, a
     stale cell, two drawings for one sprite, `Timing.Blocks`. The window would
     only be a dialog to dismiss on every save. Checked first, because opening
     the window for an overflow is pointless while a stale cell would still
     stop the write.
   - **The window** (`NeedsTheArtist`, `NeedsADecision`). What it can resolve,
     or what would change the game in a way nobody drew: ink past a cell (its
     clip option), a cell on a checkerboard sheet (its cleanup), a Ready sprite
     another clip also shows, an animation event the new timing leaves past
     the clip's end (`GameTimingChange.EventsPastEnd`). Nothing is written
     until its button is pressed.
   - **Written.** The status line names what was written and everything the
     window would have shown beside it: a timing that could not be written
     (`NotWritten`: a drawing with no sprite, which asking on every save while
     frames are added would make useless), skipped sprites, the plan's notes
     (rounded keys, a background colour laid under the redraw), and the backup
     folder.
3. **The document again**, when the game was written, so the record's new
   hashes go into the same command. A failure part-way also saves again,
   because the record follows what landed. The tab is captured before the
   save and checked after: a save that did not land (counted with
   `DocumentTab.Saves`, because a clean tab is still clean after a cancelled
   picker) never reaches the game.

What never reaches the game: autosave, crash recovery, the unsaved-changes
prompt on closing a tab (closing the app must never open a write-back window),
and anything an agent can call. IPC has no save, and `preview_write_back`
stays read-only. **File ▸ Write back to game…** stays as the way to look before
writing.

Evidence: `GameSaveWriteBackTests` covers each outcome against a real fixture
project (written, nothing, each kind of decision, no linked folder, a document
not from a game) and the view model's document, game, document order with the
record saved.

## Growing a sheet that starts empty (Q315, Q318, Q319)

**Designed 2026-12-02.** The owner chose (Q315, against the recommendation of a
re-runnable export) to grow sheets that start empty **through the link**, so
one path serves sheets born in either application. This is the MVP.

### The flow

1. With a game linked, **New game clip…** asks for a folder under `Assets/`, a
   name, a cell size, a rate, a pivot (feet or centre) and whether it loops.
2. Lightbox creates four files in that folder: `<name>.png` (one transparent
   cell), its `.meta` (Sprite, Multiple, no sprites yet), `<name>.anim` (one
   blank key, so it is already a sprite clip Unity and the scan both list) and
   its `.meta`. Pressing **Create** in that dialog is the artist's OK for these
   four files, and nothing else is written. A document opens on a canvas the
   size of one cell, with a Drawing layer and no placeholder.
3. The artist draws. **Write back to game** works as it does for any clip. It
   shows the same preview and writes nothing until confirmed. A drawing that
   has no sprite yet becomes a **new sprite** in the next free cell of the
   grid. The `.meta` gains its rect, pivot and ids, and the `.anim` gets one key
   per exposure, holds included.
4. Unity picks the files up when its window regains focus (Q310).

### Which sheets grow (Q318)

Only sheets made by *New game clip*. The document records the grid on its
`gameSource` (`grid`: the texture's guid and path, the cell size, the column
count and the pivot), absent on every other document. A clip opened from the
game clips docker has no grid, so a new frame there is still *not written — the
clip has no sprite for it*, as before. Growing a sheet Unity sliced on a grid is
the follow-up. It reuses the same layout with the grid read from the sheet.

### The layout, and why the sheet grows upward (Q319)

Unity measures a sprite's rect from the texture's **bottom**. Adding rows at the
bottom of the PNG would raise every existing rect's `y`, and so move every
sprite. Only width added on the right and rows added on **top** leave each
existing rect exactly where it was, in Unity's numbers and in its pixels.

- Cell *i* is column `i mod C`, row `i div C`, with row 0 at the **bottom**. Its
  Unity rect is `(col·w, row·h, w, h)`, which never changes.
- `C` is fixed when the clip is created: as many cells as fit in 2048 px, at
  least one. A clip of up to `C` frames is a single strip that widens, and then
  each new row goes on top. A long sheet therefore reads bottom row first in an
  image viewer. That is the price of rects that never move.
- The texture is `min(n, C)·w` wide and `⌈n / C⌉·h` tall, and one cell for an
  empty clip. Growing copies every existing row unchanged, `addedRows · h` rows
  lower in the PNG (top-left coordinates), with new transparent pixels around it.
- A **free cell** is a grid cell that no sprite in the `.meta` occupies, taken
  lowest index first. A sprite the artist removed from the clip stays in the
  sheet, because a prefab may still point at it, so its cell is never reused.

### Ids Unity accepts

- **Asset GUIDs** (the PNG and the `.anim`): 32 lower-case hex digits, random,
  as Unity writes them. Each is checked against every guid the scan knows.
- **Sprite ids**: minted by the Q309 `.meta` writer (`UnityTextureMetaWriter`),
  which is reused, not copied. Growing passes every existing sprite back at its
  own rect, so the writer's identity-by-overlap (Q316) keeps every name and id.
  The write is refused unless all of them are *kept* and none is *removed*. The
  `internalID` is a non-zero 32-bit number and the `spriteID` 32 hex digits,
  which is what Unity 6 writes in the fixture project, where the writer
  formerly minted 64-bit numbers. Unity reads both. The narrower form is the one
  it produces.
- **Proved in Unity, not only by reading YAML**: the end-to-end test grows a
  sheet from nothing to 1, 3 and 5 frames, and after every refresh asks Unity
  for the sprite count, each earlier sprite's id, rect and pivot, the clip's
  keys and timing, and whether a prefab's SpriteRenderer that points at sprite 0
  still resolves.

### Writing, and what can go wrong part-way

The `.anim` keys come from Q311's timing writer (`UnityAnimWriter`), also
reused. A grid document's timing is planned like any clip's, three-way against
the record and the file, with one difference: a drawing with no sprite, or one
whose sprite is a blank key, that now has ink gets the next free cell instead of
being reported as unwritable.

Every file is staged beside its original and proved before any is replaced:

- The PNG is decoded again beside the original. Every original pixel must be
  where growth moved it, every new cell must be the drawing, and everything else
  in the grown area must be transparent.
- The `.meta` is read back by the link's own reader. Every old sprite must have
  its id, rect and pivot, and every new one the rect it was given.
- The `.anim` is read back as exactly the planned keys.

The renames then run **PNG, `.meta`, `.anim`**, in that order. Upward growth makes
each prefix safe:

- After the PNG alone, the old `.meta`'s rects still describe the old sprites in
  the taller texture.
- After the `.meta`, the new sprites exist but no key uses them yet.

The record follows each file as it lands. If the write stops part-way, the
artist sees which files landed, and the next write-back takes up from there.

The PNG and the `.meta` must both hash the same at the write as at the preview.
A sprite added in Unity in between stops the write rather than taking its cell.

**What the sensitivity review changed** (it blocked the first build under W4):

- **Old sprites are copied whole.** The writer used to write every kept sprite
  fresh. Growing would then silently reset a physics shape, a 9-slice border, an
  outline, a rig or custom data set in Unity. Now `WithSprites(keepUnmoved:
  true)` copies an unmoved sprite's entry line for line, and the proof checks
  each old entry is byte-identical
  (`GrowingKeepsEverythingSetOnAnOldSpriteInUnity`).
- **The record follows the `.meta` when it lands.** The new sprites are recorded
  at once as `unkeyed`. If the clip's rename is then refused, the next
  write-back keys them instead of minting a second set. An unkeyed record is not
  part of the clip's timing until its keys land.
- **Only a sheet New game clip made grows, by a mark on disk.** The sheet's
  `.meta` carries `userData: lightbox-new-game-clip`. Unity keeps that field
  for tools, and the end-to-end run shows it surviving Unity's own rewrites of
  the `.meta`. Growth requires the mark, so a document naming any other sheet's
  guid grows nothing, even a sheet sliced on a grid.
- **The grid is bound to the clip's own sheet.** It is refused if:
  - the record or the clip shows a sprite on another texture;
  - the guid is missing, or the pivot is outside the cell.

  A hostile document cannot point growth at another sheet.
- **Unity's own settings are checked.** Growth is refused if:
  - the sheet is set to be rescaled to a power of two, which would move every
    rect;
  - its Max Size, or an overridden platform's, is below the grown size, which
    would scale the whole sheet down.

  Each refusal says which setting to change.
- **The drawing for each new sprite comes from the plan**, not from the live
  document at write time.

### Not in the MVP

- An agent cannot create a clip. Creating files in the game is a write, and
  writing stays a human step. An agent draws on the clip once it exists and
  previews the write-back with `preview_write_back`, which lists the new sprites.
- A new clip is not attached to an Animator or a prefab; the artist drags it on
  in Unity.
- Reopening a grown clip from the docker opens it as an ordinary clip, without
  its grid (Q318). Keep the document to keep growing it.

## What is deliberately not in this

- **New frames in a sheet the link did not create.** Since Q311 the `.anim`'s
  keys are written. New frames, which need new sprites in the `.meta`, are
  written only into a sheet made by *New game clip* (Q318, above). In any other
  clip a frame added in Lightbox is still reported as *not written — the clip
  has no sprite for it*.
- **A live preview while drawing.** Unity sees a clip only after a write-back
  (Q321). Showing it sooner would mean writing temporary assets into the game
  on every stroke, which skips the preview, the checks and the backup.
- **Sending the Editor anything but its own *Assets ▸ Refresh*.** No C#
  (`eval`, `run_script`), no selecting the clip, no Play Mode (Q321).
- **Other engines.** The record has `engine` so Godot can follow; nothing else
  is designed here.

## Refreshing the open Editor (Q321)

Q310 first chose no connection, because Unity reimports a changed PNG when its
window regains focus. The owner reversed that the same day (Q321). Now, after
anything Lightbox writes into the game, the Unity Editor open on that game
reimports at once.

- **When.** After every write that changed files: *Write back to game* (whole
  or in part), *Make transparent* (Q314), *Write slicing* (Q309) and *New game
  clip* (Q315, which closes without waiting for Unity). Nothing written means
  nothing is asked. If save and write-back become one command,
  the refresh follows the write, not the command.
- **How.** `UnityCliEditorLink` uses Unity's own CLI (`unity` 1.1+) and makes
  two fixed calls. First, `unity status --project-path <game> --format json`
  finds a **ready** Editor whose project is exactly the linked folder. Then
  `unity command menu "Assets/Refresh" --port <its port>` runs Unity's own
  *Assets ▸ Refresh* in it. The CLI reaches the Editor through Unity's Pipeline
  package (`com.unity.pipeline`) in the game project. Lightbox never installs
  that package.
- **Absent by default.** Each of these gives `NoEditor`, which shows nothing
  and is not an error:
  - no CLI on PATH or in `%LOCALAPPDATA%\Unity\bin`;
  - no Editor, an Editor on another project, or one still compiling;
  - no Pipeline package;
  - a CLI that hangs (60 s; `status` alone was measured at 13 s) or answers something it cannot read.

  There is no setting, and nothing goes in the project file.
- **Said when it matters.** A refresh adds *The open Unity Editor has picked it
  up.* to the result line. An Editor that refuses or times out (90 s) gets one
  sentence beside the write, never in place of it. The write already stands,
  and Unity still catches up on focus.
- **Auto Refresh off makes no difference.** *Assets ▸ Refresh* also compiles any
  scripts waiting in the project, even for an artist who turned Unity's Auto
  Refresh off, and in Play Mode that can stop play. The owner chose to refresh
  anyway (Q321), because the CLI reports neither the preference nor Play Mode.
- **Two small costs, accepted.** The CLI is looked up once, the first time a
  dialog that writes into the game opens, on the UI thread. That is one file
  check per PATH entry, so an unreachable network folder on PATH would delay
  that first opening. And a timed-out run stops the CLI but not a helper it
  started, which is the CLI's own to stop.
- **The menu command's name.** The Pipeline package renamed it: it is
  `editor invoke_menu` from 1.0 and `menu` in 0.6. The link tries the new name
  and falls back to the old one only on "no such command" (exit 13).
- **The trust line.** Only two things vary: the linked folder and a port
  number read back from the CLI. The folder must be a full path, so it can
  never read as a CLI option. Both travel as separate process arguments, never
  through a shell, and no code is ever sent to the Editor. `IUnityCli` is the
  seam, so the suite never needs Unity (`UnityEditorLinkTests`). The local E2E
  proves the real path: its write-back refreshes the fixture Editor, and the
  test no longer refreshes on its own before it reads what Unity imported.

## Surfaces (the registration checklist)

- **Project window**: *Link game project…* (folder picker, Unity detected by
  `Assets/` + `ProjectSettings/ProjectVersion.txt`).
- **Game clips docker**: characters → clips with checkboxes, a thumbnail strip,
  frame count, fps, shared-atlas marker; *Open selected*.
- **File menu / `ShortcutMap`**: *Write back to game* (Ctrl+Shift+W proposed)
  — enabled only on a document with `gameSource`.
- **MCP**: `list_game_clips`, `open_game_clip`, `preview_write_back` (returns the
  diff report and the comparison image); write-back itself stays a human
  confirmation.
- **Manual**: a new section, *Working on a game's animation*.
- **Roadmap**: Pillar 5 item *Round-trip a game engine's clips* with evidence
  anchors `UnityAnimReader`, `UnityTextureMeta`, `GameLinkWriteBack`,
  `AWriteBackLeavesEveryPixelOutsideItsCellsUntouched`,
  `AChangedGameFileStopsTheWriteBack`, `CellsOfDifferentSizesLineUpByPivot`.

## Build order

1. Readers + scanner, tested against fixture copies of the three shapes
   (a grid sheet with sidecar, a hand-sliced atlas shared by two clips, a
   single-sprite clip). No UI.
2. Open-as-document: canvas by pivot, placeholder layer, exposures.
3. Write-back core with the diff proof and freshness check — tests first,
   including one that deliberately writes to a wrong rect and must abort.
4. Write-back dialog with the comparison strip.
5. Project link + clips docker, MCP, manual, roadmap.

Steps 1–3 are where the risk is and are useful on their own via MCP; 4–5 are
surface.

## The end-to-end test (local-only)

One command runs the whole round trip against a real Unity Editor:

```
python3 scripts/unity_e2e.py            # --fresh to rebuild the fixture project
```

It needs Unity 6.5 or later, an active licence and Unity's CLI 1.1 or later
(`unity`; older CLIs cannot send grouped commands such as `script eval`). It is
`UnityLinkEndToEndTests` in the App suite, which skips unless
`LIGHTBOX_UNITY_E2E=1` — so CI, which never sets it, sees a skip and needs no
Unity. The script sets it and reports a skip as a failure with the reason.

**The game is Unity's own, made on the spot (Q308).** A bare project is created
once under `%LOCALAPPDATA%\Lightbox\unity-e2e\LightboxLinkE2E` (never in the
repository). If no Editor is open on it, the test starts a headless one and
closes it afterwards; one already open is used and left open. Each run, the live
Editor runs `UnityE2E/MakeFixture.cs` through `unity command script eval`: a
2×2 sheet of 32-pixel cells (two rows, so a cell written into the wrong row
shows), sliced through the Sprite Editor's data provider with one off-centre
pivot, and a 12 fps clip keyed to the four sprites. Each cell also holds a
transparent pixel that keeps a colour and a half-transparent one, which an
encoder that premultiplied or normalised would change. The first run spends a
few minutes on Unity's import; after that a run with no Editor open takes about
a minute and a half, and with one open about twenty seconds.

The project carries a `.lightbox-e2e-fixture` marker. The test refuses to run
in a non-empty folder without it, and `--fresh` refuses to delete one, so neither
can be pointed at a real game. The Pipeline package is pinned (1.0.1). Two runs
at once share the one fixture and are not supported.

**Then the trip, through the doors an agent and an artist have:**

1. The Game clips docker's `Link` links the project — no tool takes a folder (S2).
2. `list_game_clips`, `open_game_clip`, `draw_strokes` (a mark on `Hero_2`'s
   frame) and `preview_write_back`, called as the `LightboxTools` methods over a
   private pipe to a real `IpcServer` (`PipeBridge.PipeNameOverride`, internal
   and async-local, so it never reaches the artist's running Lightbox). The
   preview must report `Hero_2` ready and the other three not drawn, picture
   exactly one row with the ink on the redraw side only, and write nothing.
3. The *Write back to game* dialog's own `Preview` and `WriteBack` — there is
   still no agent-facing write.
4. Unity reimports (`AssetDatabase.Refresh`), and `UnityE2E/Inspect.cs` reads
   back what Unity loaded.

**What it proves.** In the texture Unity loads, `Hero_2`'s pixels changed, carry
the ink and no longer show the old figure; the other sprites' visible pixels did
not change; every sprite's rect and pivot as Unity's importer holds them are
unchanged, as is the clip's sprite per key. On disk, `Hero.png.meta` and
`Run.anim` are byte-identical, and every PNG pixel outside `Hero_2`'s cell is
unchanged, transparent and half-transparent ones included. Inside the cell
(located from Unity's rect, not from Lightbox's record), the bar is on the row it
was drawn on and the corner dot is where it was put, not where a flip or mirror
would put it. The original sheet is in the backup folder, byte for byte.
Writing the cell upside down turns the run red (checked by breaking it on
purpose; Lightbox's own staged-file check refuses the write).

**It also pins today's behaviour that a redraw replaces the cell.** The game's
figure is gone from both the preview's right-hand side and the written sprite.
That is the design (only the drawing layer is written), but nothing tells an
agent or an artist it happens, so an agent that "adds a mark" produces a sprite
that is only the mark.

**What it found on its first run.** Unity's importer bleeds colour into
transparent pixels (alpha is transparency), and the bleed crosses sprite
borders — so redrawing one cell changes its neighbour's *invisible* RGB in the
loaded texture. That is Unity's import, not the write (the PNG outside the cell
is untouched), so the in-Unity comparison hashes transparent pixels as clear.

**Real sheets.** `--sheets DIR` (with `--grid FILE=CxR` for a sheet only a grid
describes) runs the same trip on every PNG in a folder. Each is copied into the
fixture project and never into the repository. A real sheet has no slicing, so
the run tries Unity's Automatic, then Lightbox's reference-sheet slicer, then
the grid. It uses the first that holds up: more than one sprite, none covering
half the sheet, no overlaps, no more than 2% of the drawing outside every rect,
and one figure per rect. Then it draws a picture per sheet (`report/` beside the
fixture). The picture shows Unity's rects and pivots, the edited cell before
and after, and the clip as a filmstrip aligned on the pivots, so a person can
judge the cut rather than a count. Outcomes are PASS, NOT SLICEABLE (with
what each slicer got wrong) and REFUSED (a write the link declines by design).

The first run, on four downloaded sheets, found:
- Three had no transparency at all. All three have a checkerboard painted into
  the pixels. One, the run cycle, looked white at first: it is an RGBA file
  whose every alpha is 255, with a faint 20 px checker of `#ffffff` and
  `#eeeeee` (Q313).
- On the one real atlas, Unity's Automatic overlapped 31 rects (a halo of
  near-transparent pixels joins figures), and Lightbox's slicer left 32% of it
  uncut.
- An RGB-only PNG was refused, and the opaque run cycle got a see-through
  cell. Since Q312 and Q313 both are refused, with a reason that names the
  checkerboard. A sheet with one flat background keeps it.

Q309 (a self-checking Lightbox slicer that writes the `.meta` once the artist
confirms) and Q312 (keep a sheet's background) came from that run.

**The exported-sheet importer rides along (B511).** The same command also runs
`TheShippedImporterKeepsOrderAndIdentityAcrossAReimport`, which is not the link
at all but the other road into Unity: **Export for a game engine** in the Unity
format, and the `LightboxSheetImporter.cs` it ships. It exports a twelve-frame
document into `Assets/LightboxE2EImport`, lets Unity compile the script, runs its
`Import` (`UnityE2E/RunImporter.cs`), points a prefab at `Walker_5`
(`UnityE2E/ReferenceSprite.cs`), then re-exports with frame 5 recoloured and
imports again. `UnityE2E/InspectImport.cs` reads back the clip's keys, every
sprite's id and file id, every `.anim` in the folder and the prefab's sprite.
The keys must run `_0` to `_11` in order, the ids must not change, the prefab
must still hold `Walker_5`, and `Walk.anim` must be the only clip, with the
same GUID.

**What it does not prove.** The window and its menu (the dialog is driven, not
clicked); the stdio MCP server process (the tool methods are called in-process);
a GUI Editor noticing the change on focus (since Q321, the write-back's own
live refresh is what makes Unity import it);
sheets Unity packs differently (one grid-sliced sheet only); the blocking paths
(stale, overflow, a sprite shared with a second clip). It also reads where
`Hero_2`'s cell sits on the canvas from the document's `gameSource`. No tool
tells an agent that yet, so this is the one step where the test knows more than
an agent would.
