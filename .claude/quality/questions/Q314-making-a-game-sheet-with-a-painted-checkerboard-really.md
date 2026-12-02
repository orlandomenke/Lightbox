# Q314 · Making a game sheet with a painted checkerboard really transparent — **answered 2026-12-02: build it, in place of repainting the checker**

Raised by: the Q313 refusal. A sheet with a checkerboard painted into its
pixels is refused by write-back, and the refusal tells the artist to re-export
the sheet with an alpha channel. The owner asked whether Lightbox's own
background removal could help. It cannot, because nothing in Lightbox removes
a background from pixels:

- `BackgroundRules` decides which *layers* an export leaves out. It never
  touches pixels.
- `StripSlicer.Occupancy` reads a flat background colour in order to find the
  figures. It removes nothing, and a checkerboard defeats it.
- The magic wand and Delete work on a document's layers, not on the game's
  sheet. Write-back writes only the redrawn cells, so the checker round them
  stays in the file.

So the question was whether to build the missing step: a one-time fix that turns
a sheet's painted checkerboard into real transparency, offered from the refusal.

| | What it costs |
| --- | --- |
| **Make the sheet transparent** (recommended, **chosen**) | Lightbox works out the checker's two colours, square size and offset. It turns transparent each checker pixel that is connected to the sheet's edge, so whites and greys inside a figure survive. The original is copied outside the project first; the `.meta` and `.anim` are never touched. After that the sheet is ordinary transparent art, and the link works on it unchanged. About a day, most of it detection. Edge pixels that were smoothed against the checker keep a faint fringe. It is the first time the link rewrites pixels outside the cells being drawn, so it needs a consent step and a proof of its own. |
| Repaint the checker under each redraw (the Q313 roadmap item) | Costs the same detection work, and on purpose keeps a fault the game already shows. |
| Leave it refused | The artist fixes the sheet in another tool. |

**Recommendation:** make the sheet transparent. It fixes the asset instead of
preserving the fault, and the detection it needs is the same work the repaint
would have cost. The roadmap item for repainting the checker is replaced by
this one.

Settled while building rather than asked, because each follows from rules
already held:

- The fix is **its own step, with its own button**. It is never part of a
  write-back. It changes pixels outside every cell, so the artist sees the
  cleaned sheet before anything is written, the same as for a write-back.
- **The proof is narrower than "unchanged".** Every pixel must either be
  byte-identical, or have been one of the two checker colours, connected to the
  edge, and now be fully transparent. Nothing else may change.
