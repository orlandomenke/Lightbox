# Q312 · What a write-back does to a sheet with no real transparency — **answered 2026-12-02: keep the sheet's background**

Raised by: the Unity link's end-to-end run on real sheets (Q308). Downloaded
sheets often have no real transparency. Of four, three had none: two were RGB
PNGs with a checkerboard painted into the pixels, and one was RGBA with a
white background on every pixel. Today's write-back does two things with them:

- An RGB PNG is refused outright: "has no alpha channel, so a cell cannot be
  cleared to transparent".
- An opaque-white RGBA sheet is written, but the redrawn cell comes out
  see-through, a transparent hole in a white sheet.

| | What it costs |
| --- | --- |
| **Keep the background** (recommended, **chosen**) | When a sheet has no real transparency, a redraw is composited onto the sheet's own background colour, and an RGB PNG stays RGB. The preview says it is doing that. This matches what the artist sees in the game. |
| Refuse, explain better | Refuse RGB sheets and opaque-white RGBA sheets alike, with a message telling the artist to give the sheet real transparency first. |
| Leave as is | RGB sheets are refused, and white sheets get transparent cells. |

Still to settle when it is built: how the background colour is found. The
sheet's corners, as `StripSlicer.Occupancy` already does, is the obvious
reading. A painted checkerboard has no single background colour, and is
probably refused with that reason.

**Built 2026-12-02.** The background is read off the sheet's edge outside
every sprite's slice (the four corners only when slices cover all of it), which
must agree within 6 per channel, the slicer's tolerance. The edge rather than the
corners because a checkerboard can put one square on every corner, and slices
left out because a write-back may have inked a sprite at the edge. "No real
transparency" means an RGB file, or an RGBA file in which every alpha is 255;
one translucent pixel anywhere and the sheet is written as drawn, as before.
An edge that disagrees is refused, with the colours named; a fully opaque redraw needs no background and is written on any sheet. Reading the real
sheets pixel by pixel showed that all three without transparency are painted
checkerboards, the run cycle included (`#ffffff` and `#eeeeee`, 20 px squares).
So the rule refuses every one of them, which was asked as Q313 and kept.
See `docs/DESIGN-unity-link.md`.
