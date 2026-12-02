# Q317 · Where the game-sheet slicer puts an effects row's pivots — **answered 2026-12-02: automatically, and the rows are named**

Raised by: the art-director's review of the game-sheet slicer (Q309), which
vetoed one rule on expression. Every row's pivots sat on that row's lowest foot.
That is right for characters, and wrong for a row of fireballs and explosions:
effects have no feet, so a blast that grows from its centre hops up and down
and slides sideways when its frames play on a pivot pinned to a "ground". On
the real atlas the run tested, the fireball and burst row did exactly that.

The same review found that the shared-baseline check could never fail. The
ground was defined as the row's lowest bottom, and the check asked whether the
pivots sat on it.

What it blocks: the slicer's pivots on any sheet with an effects row, and a
baseline check that means something.

| | What it costs |
| --- | --- |
| **Automatic, named in the dialog** (recommended, **chosen**) | A row whose sprites do not share a ground — most bottoms far from the lowest — gets centre pivots, and the dialog and the agent's report name those rows. The baseline check then has teeth: a grounded row's pivots must sit on the ground most of its figures stand on. Small. A wrong guess shows in the picture, but cannot yet be overridden in Lightbox, only in Unity's Sprite Editor. |
| A per-row Feet / Centre switch | The artist decides each row, default Feet. More UI, and every effects row needs a click. |
| Automatic plus a switch | The most complete. The most work on this branch; the switch could follow as its own PR. |
| Feet everywhere, noted in the manual | The least work. Ships the vetoed behaviour. |

## How it is checked

`GameSheetSlicerTests`: a row of bursts of different heights gets centre pivots
and is reported as an effects row. A character row with a jump keeps its
ground. A row whose ground is set by one outlier fails the baseline check.
