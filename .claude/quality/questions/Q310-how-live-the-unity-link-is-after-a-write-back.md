# Q310 · How live the Unity link is after a write-back — **answered 2026-12-02: no connection; Unity picks it up on focus**

Raised by: the owner's goal of seeing edits in Unity directly. After a
write-back, an open Unity Editor reimports the PNG only when its window regains
focus.

| | What it costs |
| --- | --- |
| Nudge Unity on write (recommended) | When Unity's CLI is installed and an Editor is open on the linked project, Lightbox asks it to reimport right after a write-back. This is absent when there is no CLI or no Editor. |
| Write on every save | A per-project live-link switch. It gives up the preview-and-confirm step on each write. |
| **Leave it to focus** (**chosen**) | No connection to Unity at all. The artist switches windows. Nothing new to trust. |

The owner chose against the recommendation. Unity notices the change when its
window regains focus, which is the switch the artist makes anyway, so a CLI
connection would buy little. The design doc's "A live connection to the Unity
Editor" stays in *What is deliberately not in this*.

**Reversed 2026-12-02, superseded by Q321.** The same day, the owner asked for a
live link to an open Editor after all. Q321 chose a refresh after every write,
through Unity's CLI, whenever an Editor is found. That is close to this
question's "Nudge Unity on write" row.
