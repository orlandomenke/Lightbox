# Q323 · Where Show guides and Lock guides live in the menus — **answered: in both menus**

**Answered 2026-12-18: in both menus**, against the recommendation.

Raised by: the owner's report that guides "could not be selected or moved" on
the B515 build. A headless drag with Move and Arrow worked on every page tried.
The cause was that the guides were locked, and nothing said so. The owner went
looking under **Guides** for a lock. The switch is under **Edit**, beside
*Show rulers*, so they never found it.

What it blocks: the menu half of the lock-visibility change, on branch
`feat/ui/guide-lock-visible`.

**Recommendation was:** move *Show guides* and *Lock guides* into the Guides
menu, beside *Snap to guides*. That gives one place to look, and it costs no
lines in `MainWindow.axaml`, which sits exactly at its monolith-ratchet budget
of 4,452.

**What the owner chose, and its cost:** keep both under Edit and add them to
Guides as well. The cost is two menu entries bound to one switch. That's
harmless, because both bind the same `Workspace` property, so they can never
disagree. The file also has to give up lines elsewhere to fit the new ones,
because the ratchet does not move. The reading that makes this right: Edit is
where a person who knows Lightbox already looks, and Guides is where a person
who is looking for a guide looks. Both are true, and the second is the one that
failed.
