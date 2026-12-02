# Q320 · Saving a game-linked document writes it back to the game — **answered 2026-12-02: save writes back when nothing needs a decision**

Raised by: the owner, after Q311 stage 1 made timing go back as well as
pixels: "when we work this way write/back and save should be the same
command." Today a document opened from a game clip saves only the
`.lightbox` file, and the game changes only through **File ▸ Write back to
game…**, which always previews first.

What it blocks: what Ctrl+S does on a game-linked document, what a refused
write-back does to the save, whether the separate menu item survives, and
whether anything automatic can reach the game.

Asked as four questions, each answered with the recommendation:

| Question | Chosen | The alternatives and what they cost |
| --- | --- | --- |
| What does **Save** do with the game? | **Write if clean, else ask.** Save the document, then write back straight away when the plan needs no decision. The write-back window opens only when something does: ink past a cell, a sprite other clips share, a stale cell, a timing conflict with Unity. | *Always show the preview*: safest, but every save costs a look and a click. *Always write, no window*: fastest, but a change to a shared sprite lands unseen, and ink past a cell is clipped without asking. |
| A write-back refused at save time? | **The document saves anyway.** The `.lightbox` file always saves, so no drawing is lost; the game is left untouched, and a notice says why and offers the window. | *The whole save stops*: document and game never disagree, but work can be lost while a conflict is sorted out. |
| Does **File ▸ Write back to game…** stay? | **Kept, as the preview**: the careful path, rebindable, the window as it is. Save is the fast path. | *Removed*: save is the only route, with no way to look at a clean write before it happens. |
| Can autosave or recovery write to the game? | **Never.** Only a save the artist asked for reaches the game. | *Autosave writes back*: the game stays current, but half-finished frames land in it on a timer. |

What "needs a decision" means is the existing plan's own vocabulary, so the
save path and the window cannot disagree: anything in `Blockers`, a timing
status of Stale or NotWritten with something drawn, `SharedWith` on a Ready
cell, and ink past a cell that would be clipped. A plan with nothing to write
writes nothing and says nothing.

Writing stays a human step: Ctrl+S is the artist's own command, and nothing an
agent can call (MCP `preview_write_back`, a save through IPC) writes the game.
