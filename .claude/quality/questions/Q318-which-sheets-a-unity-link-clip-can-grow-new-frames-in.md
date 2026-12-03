# Q318 · Which sheets a Unity link clip can grow new frames in — **answered 2026-12-02: new game clips only, for the MVP**

Raised by: designing the Q315 MVP (start a sheet empty and grow it through the
link). Growing means minting new sprites in the texture's `.meta` and adding
keys to the `.anim`. That needs a free cell to put each new frame in, which
needs a grid. A hand-cut atlas has none.

What it blocks: where new frames are allowed, and whether the link must detect a
grid on a sheet it did not make.

| | What it costs |
| --- | --- |
| **New game clips only** (recommended, **chosen**) | Only sheets made by Lightbox's *New game clip* command, which records the grid (cell size, columns, pivot) on the document. Smallest, and fully proven in real Unity. A clip opened from an existing sheet still reports a new frame as *not written — the clip has no sprite for it*. |
| Any uniform-grid sheet | Also any sheet whose sprites sit exactly on one cell grid, such as Unity's *Grid By Cell Size* with no padding. Serves sheets born in Unity now. Costs grid detection, Unity's top-left slicing offset, and more end-to-end cases. Hand-cut atlases are still refused. |

Growing a Unity-sliced grid sheet is the natural follow-up, and it would reuse
the same layout code with the grid read from the sheet instead of the record.
