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
save path and the window cannot disagree: `Refused`, anything in `Blockers`
(ink past a cell among them), a Stale timing, and `SharedWith` on a Ready
cell. A plan with nothing to write writes nothing and says nothing.

**Two follow-ups, asked 2026-12-02 after the sensitivity review, both
answered with the recommendation:**

| Question | Chosen | The alternative |
| --- | --- | --- |
| A write that changes the game in a way nobody drew: an event left past the clip's new end, keys rounded onto the frame grid, a background colour laid under the redraw | **Events ask, the rest is said.** An event past the end opens the window, for the reason a shared sprite does: gameplay would change unseen. Rounded keys and the background colour are written and named in the status line. | *All ask*: an opaque sheet would open the window on every save. *All said*: a stranded event would be one line of status text. |
| A refusal the window cannot fix: no linked game, a sprite or the timing changed in Unity, a whole-plan refusal | **Status line only.** The document saves, and the status line says why the game was not written and what fixes it. The window still opens for what it can resolve: ink past a cell, a shared sprite, a checkerboard sheet, a stranded event. | *Window every time*: a stale clip costs a dialog on every Ctrl+S. |

**And one from the UI review, asked the same day:** the window is covered
while Save writes the game. Should that cover wait before appearing?
**Chosen: about 200 ms (the recommendation).** Input is held off from the first
instant, but the cover shows only if the write is still running, so a quick
save does not flash the canvas on every Ctrl+S. The *Opening…* cover still
shows at once. *Show at once* would have matched it, at the cost of a flash
on every game save.

Two details settled while building it, not asked, and open to overruling:

- **NotWritten timing is said, not asked.** A drawing the clip has no sprite
  for is not something the window can resolve, and asking on every save while
  the artist adds frames would make Save useless. The cells are written, and
  the status line says the timing was not.
- **The close prompt saves the document alone.** Closing a tab or the app with
  unsaved changes never opens a write-back window. Only File ▸ Save and Save
  as… write back.

Writing stays a human step: Ctrl+S is the artist's own command, and nothing an
agent can call (MCP `preview_write_back`, a save through IPC) writes the game.
