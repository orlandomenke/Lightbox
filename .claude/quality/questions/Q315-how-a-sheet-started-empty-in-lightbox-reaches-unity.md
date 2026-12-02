# Q315 · How a sheet started empty in Lightbox reaches Unity — **answered 2026-12-02: an MVP through the link, after the timing work (Q311)**

Raised by: the owner asking whether a sprite sheet can be started empty and
built up frame by frame, with Unity showing the result as it grows. Today there
are two separate paths, and neither one does this:

- **The game link** (Q300, Q309–Q312) only edits sprites that already exist. A
  frame added in Lightbox is reported as *not written — the clip has no sprite
  for it*, so an empty clip has nothing to write into.
- **Export for a game engine** with the Unity format writes the sheet, a sidecar
  and an importer script. *Assets ▸ Lightbox ▸ Import selected sheet* slices it,
  sets pivots and builds clips with their timing. But it is one-shot. Reading
  `UnityExporter.cs` shows three things that break when it is run again:
  - every import mints new sprite ids (`GUID.Generate()`), so prefabs and scenes
    that reference the old sprites lose them;
  - every import creates a new clip (`GenerateUniqueAssetPath`) instead of
    updating the old one;
  - sprites are sorted by name with an ordinal compare, so a clip with 11 or more
    frames plays `_0, _1, _10, _2…`.

  None of these has been confirmed in Unity yet.

| | What it costs |
| --- | --- |
| Re-runnable export (recommended) | The Lightbox document stays the source. The export runs on save or on a status change, and the importer re-applies itself with stable sprite ids and clips updated in place. Unity still writes its own `.meta`. Pixel edits made in Unity do not flow back. |
| **Through the link** (**chosen**, as an MVP) | Start from an empty clip in Unity. The link writes new sprites into the `.meta` and new keys into the `.anim`, so one path serves every sheet. This is the largest build, and Lightbox writes Unity's files for every frame added. |
| Decide after Q311 | Build the timing for existing clips first and come back to this. |

The owner chose against the recommendation, for one path that serves sheets
born in either application. Order: **the timing work (Q311) first**, then a
link MVP to see whether growing a sheet this way works. The MVP shares its hard
part with Q311's last step, new frames, which means minting sprite ids Unity will
accept in the `.meta`. It also depends on Q309's decision to let Lightbox write
the `.meta`.

The three re-import defects above stand on their own. They are bugs in the
export path whichever route is used.
