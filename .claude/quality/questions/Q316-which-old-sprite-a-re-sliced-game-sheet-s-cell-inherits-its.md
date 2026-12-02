# Q316 · Which old sprite a re-sliced game sheet's cell inherits its identity from — **answered 2026-12-02: the one it overlaps most**

Raised by: the sensitivity-guardian's review of the game-sheet slicer (Q309),
which blocked on it under W4. A clip points at a sprite by its id. When Lightbox
re-slices a sheet that already has sprites, the writer kept an old sprite's id
for every new cell with the same name. Names follow reading order (`Hero_0`,
`Hero_1`, …), so they follow position. Re-slicing Unity's own 85-rect cut into
73 cells would have kept `Hero_10`'s id on whatever the tenth new cell held. A
clip showing `Hero_10` would then show a different figure. Nothing said so,
because the dialog counted it as "kept".

What it blocks: writing the `.meta` of any sheet that is already sliced, which
is the common case in a real game.

| | What it costs |
| --- | --- |
| **By overlap** (recommended, **chosen**) | Each new cell takes the name and ids of the old sprite whose rect it overlaps most. The match is one to one, and the overlap must be more than half the larger of the two rects. A clip that showed a figure still shows that figure, now cut better. New cells with no match get names no old sprite had. Old sprites with no match are listed as removed before the write. On a re-sliced sheet the names are no longer in reading order. A bit more code. |
| By name, warn on moves | Keeps the rule. Every kept name whose rect moved to another drawing is listed as a warning, and the artist re-points those frames by hand in Unity. |
| Fresh ids, all removed | Never reuses an id. Every clip that uses the sheet loses its frames. |

The same review found that ids kept in an older importer's
`internalIDToNameTable` were not read at all. That is a defect, not a choice,
and it is fixed beside this. A Single-mode sheet's one sprite matches no cell,
so it is listed as removed.

## How it is checked

`UnityMetaWriteTests`:
- A cell that overlaps an old sprite takes its name and id, whatever its position in the new order.
- A cell that overlaps nothing gets a name no old sprite had.
- An old sprite that nothing overlaps is listed as removed.
- Ids held only in the legacy table are read and matched the same way.
- A Single sheet's sprite is listed as removed.
