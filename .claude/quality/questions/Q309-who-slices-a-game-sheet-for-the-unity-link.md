# Q309 · Who slices a game sheet for the Unity link — **answered 2026-12-02: Lightbox slices, the artist confirms, then it writes the `.meta`**

Raised by: the Unity link's end-to-end test run on real sheets (Q308), which
judged each slicing and drew it for a person to check. Neither slicer was good
enough. On the one sheet with real transparency (a fighter atlas):

- Unity's Automatic slicing gave 85 rects, 31 of them overlapping. A faint halo
  of near-transparent pixels joins neighbouring figures.
- Lightbox's reference-sheet slicer (`StripSlicer.Detect`) left 32% of the
  drawing in no rect, dropping whole rows, and put several figures in one rect.

The owner's goal, stated alongside: streamline sprite animation and editing,
with the sheet editable from either application.

What it blocks: the slicer, and everything after it that needs good cells.

| | What it costs |
| --- | --- |
| **Lightbox slices, artist confirms** (recommended, **chosen**) | A game-sheet slicer in Lightbox that checks its own result: no overlaps, full coverage, one figure per cell, trimmed to content, a shared foot baseline. While a check fails it retries with adjusted settings (alpha noise floor, gap, merging detached parts). It shows the slicing picture, and writes rects and pivots into the `.meta` only after the artist confirms. Reverses Q300's "never write the `.meta`" for this one case, so it needs a sensitivity review of writing Unity's files. |
| Lightbox proposes, Unity applies | The same slicer, but the rects go to Unity through its CLI and Unity writes its own `.meta`. Unity stays the only writer of its files, but every slicing needs the CLI and a running Editor. |
| Slicing stays in Unity | Lightbox only reads slicing. The least work, but it is where the real-sheet run showed the time goes. |

## How it is checked

The end-to-end test's per-sheet judgement and picture (`--sheets`) are the
acceptance test. A slicing passes only if it has no overlaps, leaves at most 2%
of the drawing outside every rect, and puts one figure in each rect, and a
person agrees with the picture.
