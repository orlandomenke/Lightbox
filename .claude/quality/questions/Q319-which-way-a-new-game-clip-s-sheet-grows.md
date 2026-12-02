# Q319 · Which way a new game clip's sheet grows — **answered 2026-12-02: a strip, then rows upward**

Raised by: designing the Q315 MVP. The hard requirement is that a sprite never
moves or changes id when the sheet grows. Unity measures a sprite's rect from
the texture's **bottom**, so adding rows at the bottom of the PNG would raise
every existing rect's `y`. Only width added on the right and rows added on
**top** leave every existing rect exactly as it was.

What it blocks: the layout of every sheet the link grows, and how the sheet looks
in an image viewer or Unity's Sprite Editor.

| | What it costs |
| --- | --- |
| **Strip, then rows upward** (recommended, **chosen**) | Frames fill one row left to right, widening the sheet, up to a fixed column count: as many cells as fit in 2048 px, at least one. Then a new row is added on top. A short clip stays one strip. A long sheet reads bottom row first in an image viewer. |
| One strip only | Never adds rows. Natural reading order, but hits texture size limits (8192 px on many platforms) at, for example, 64 frames of 128 px. |
| Rows downward, rects move | Reads top-down like an ordinary sheet, but every existing rect's `y` changes each time a row is added. Ids still hold, but it breaks the rule that rects never change, and every sprite is rewritten on each growth. |
