# Q324 · How a locked guide says it is locked — **answered: both**

**Answered 2026-12-18: a status line on the press, and a locked look.** The
recommendation was the status line alone. The owner added the second.

Raised by: the same report as Q323. Guides were locked, Move and Arrow pressed
on them and nothing happened, and nothing on screen said why. *Lock guides*
dimmed nothing and changed no cursor. The guide simply was not there to grab,
which reads exactly like a bug.

What it blocks: the feedback half of `feat/ui/guide-lock-visible`.

**Recommendation was:** when the guides are locked and Move or the Arrow
presses on a guide, say so in the status line and name where the switch is.
It adds no chrome over the artwork, which is the design rule guides were built
around (`GuideDragEnabled`'s remarks).

**What the owner chose:** that, and **locked guides look locked**: a distinct
style, so the lock is legible before anyone reaches for a guide.

The cost: the guide rig's look now carries one more state alongside scenery,
reachable, hovered and selected. The locked style must stay quieter than
scenery, never louder, because a lock means "leave the rig alone" and a lock
that draws the eye defeats its own purpose.

**Built 2026-12-18, with one consequence to know about:** a locked **grid** is
fainter but solid, not dashed. Perf-warden measured the dash on every guide at
5-7x the cost of an unlocked paint (+24 ms at a hundred guides, past a 60 Hz
frame), and a grid's lines are the ones that fill the view. Every other locked
guide is dashed, and dashed segments are cut to the view before they are drawn.
LockedGuidePaintCostTests holds the cost at parity. Say so if a locked grid
must be dashed too; the price is that frame.
