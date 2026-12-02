# Q313 · A write-back onto a sheet with a painted checkerboard — **answered 2026-12-02: refuse it, and ship the flat background**

Raised by: building Q312 ("keep the background"). Q312 was decided on the
reading that one of the downloaded sheets had a plain white background. Read
pixel by pixel, it does not. All three sheets with no real transparency have a
**checkerboard painted into the pixels**, the "transparent" pattern an image
editor shows, saved as colour:

| Sheet | Kind | The pattern |
| --- | --- | --- |
| the run cycle | RGBA, every alpha 255 | 20 px squares, `#ffffff` / `#eeeeee` |
| the explosion (`EJ_9Do`) | RGB | about 10 px squares, `#ffffff` / `#cccccc` |
| `04` | RGB | about 12 px squares, about `#d6d6d6` / `#acacac`, noisy |

What it blocks: whether Q312 helps any of these sheets. Reading the colour off
the corners and refusing when they disagree, as Q312 anticipated, refuses all
three. EJ_9Do stays refused, for a reason that now says what is wrong. The run
cycle goes from writing a see-through hole to being refused.

| | What it costs |
| --- | --- |
| **Refuse, and ship the flat background** (recommended, **chosen**) | Sheets with one flat background colour keep it, RGB stays RGB, and a checkerboard is refused with a reason that names it and says to give the sheet real transparency. None of the four real sheets gains anything today. Checker support is a roadmap item of its own. |
| Continue the checker | Work out the two colours, the square size and the phase along the border, and repaint the pattern under each redraw so the cell matches the sheet. About another day of work. It is fragile on `04`, whose values are noisy. And it keeps, on purpose, an asset that already shows a checkerboard in the game. |
| Lay the redraw on the top-left colour | Ignore the disagreement and use the top-left corner (white). The result is a flat white cell inside a checkerboard. That is visibly wrong, though it never touches a pixel outside the cell. EJ_9Do would pass. |

**Recommendation:** refuse. A checkerboard in the pixels is already a fault in
the game: the game shows a checkerboard round every sprite. Repainting it
faithfully preserves the fault, and laying a redraw on one of its two colours
makes it worse. The refusal names the cause and the fix, which is real
transparency, so the artist knows what to do next.

**Followed by Q314 (2026-12-02):** the roadmap item became making the sheet
really transparent, in place of repainting the checker.
