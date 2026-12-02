# Q311 · Whether the Unity link edits a clip's timing — **answered 2026-12-02: yes, after the slicer (Q309)**

Raised by: the owner's goal of editing frames and animation, not only the
pixels of existing sprites. Today a clip's `.anim` is read-only. A frame added
in Lightbox is reported as *not written — the clip has no sprite for it*.

| | What it costs |
| --- | --- |
| **Yes, after slicing** (recommended, **chosen**) | Comes after Q309's slicer. First holds and frame order, which rewrite only the `.anim`'s keys. New frames come last, because they need new sprites, which means minting sprite ids Unity will accept in the `.meta`. Each lands separately, with its own design note and tests. |
| Yes, first | Faster for clips whose sheets are already well sliced, but leaves the slicing gap open. |
| Not yet | `.anim` stays read-only. |

Writing the `.anim` reverses a line in docs/DESIGN-unity-link.md, *What is
deliberately not in this*. That design section is written when the work starts.
