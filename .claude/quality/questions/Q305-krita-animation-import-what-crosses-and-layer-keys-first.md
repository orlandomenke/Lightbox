# Q305 · Krita animation import: what crosses, and layer keys first — **answered 2026-11-30**

Raised by: starting the roadmap item *Open a Krita file, animation included*.
The owner animates in Krita as well as painting there, and PSD carries one frame.

What it blocks: the `.kra` importer, and — by answer 5 — a feature in front of it.

**What the owner's own files use**, surveyed before asking so the questions were
about real cases rather than the format's every corner (42 `.kra` files, about 15
animated):

- Every keyframe in every file is on the `content` channel — new drawings. No
  file keyframes opacity or transform.
- Three files show one drawing at several places on a layer (Krita's cloned
  frames) — a hold in Lightbox's terms.
- Four animated files carry a **visible, static transform mask**, all free
  transforms: two pure moves, two a move with a slight scale.
- 192 groups; 191 are Normal at full opacity and so mean no isolation. None of
  the files link audio.

## The answers

1. **Transform masks: bake into the drawings** (recommended). A free transform
   is applied to every drawing on the layer at import and the status line says
   so. Warp, cage, liquify and mesh masks are refused by name. *Cost:* the mask
   is gone after import, and resampling will not match Krita's to the pixel.
2. **Frames: all of them, and Krita's range becomes the playback range**
   (recommended). Nothing in the file is dropped.
3. **Audio: left behind with a note** (recommended). Krita links audio rather
   than storing it, and following a path out of an imported file is a trust
   boundary the importer would otherwise not have.
4. **Animated opacity and transform: build layer keys first** — *against* the
   recommendation, which was to refuse them for now and roadmap the keys
   separately. Asked why Lightbox has no such keys, the answer was that nobody
   decided against them: effect parameters, the camera and armature poses are
   all keyed already, and a layer's opacity and transform simply never were.
   The owner chose to close that gap before the importer rather than after.
   *Cost:* the importer waits on a feature of its own (timeline, render path,
   file format, MCP) that none of the owner's current files need; the gain is
   that the importer maps Krita's property keys from its first version rather
   than refusing them, and that frame-by-frame work gets tweened layer moves and
   fades in the same stroke.

## The layer keys themselves (asked the same day, all three recommended)

5. **Per channel, on `EffectParam`.** An optional `Layer.Motion` block holds
   opacity, X, Y, rotation and two scales, each its own keyed value with the
   existing eases, plus a pivot. Channels key independently, as Krita's do, so
   the importer maps rather than merges. *Alternative declined:* one combined
   key like `CameraKey`, which pins every channel whenever one is keyed.
6. **The mark lands under the pen.** A stroke on a displaced layer is stored in
   the layer's own space and the pen is mapped through the inverse transform.
   This reaches the live drawing path, so the latency lab runs before merge.
   *Declined:* refusing to paint while displaced; drawing the layer at rest
   while painting.
7. **Fields and the timeline first, a canvas gizmo on a later branch.** Keys
   are set from the layer's opacity and from X/Y/rotation/scale fields, shown as
   ticks on the layer's row, undoable, in `ShortcutMap`, and reachable over MCP.
8. **A Motion docker of its own** (asked 2026-11-30) — *against* the
   recommendation, which was a section in the Scene panel. The owner chose
   the cleanest home over the cheapest: a docker registered in the workspace
   like any other, able to hold the canvas gizmo's controls later. *Cost:*
   docking registration, layout defaults and a menu entry on this branch,
   where the Scene section would have needed none.

## Found on review, and what was done (2026-12-01)

- **The pivot started on the canvas corner** (art-director, a veto). It is now
  null until placed, and the first turn or scale key places it on the middle
  of the drawing on that frame — from the docker and over MCP alike, inside
  the same undo step. A pivot placed at 0,0 on purpose stays there.
- **Two finite keys could tween to infinity, and a save then threw**
  (sensitivity-guardian, blocking). Every channel is bounded where it is
  evaluated and where it is stored, MCP refuses values past the bounds, and
  the pen refuses a scale under 0.001.
- **An older build opens a keyed file without complaint** (sensitivity W2,
  noted, not changed): Q230 carries the motion block through, but the older
  build draws the layer unmoved and paints in page space on it, so marks made
  there land elsewhere when the newer build reopens it. Consistent with Q230
  and Q234; a version bump would refuse such files in older builds instead,
  and is the owner's call if it matters.
- **Opacity eases linear by default**, everything else in-out; the ease names
  are the timeline's words; the MCP ops are `set_layer_motion_key` and
  `clear_layer_motion_key`, so they cannot be mistaken for `set_key`.
