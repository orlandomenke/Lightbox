# Q321 · How live the Unity link is: refresh the open Editor after a write-back — **answered 2026-12-02: refresh after every write, through Unity's CLI, on whenever an Editor is found**

Raised by: the owner reopening Q310 on the same day. Q310 chose no connection at
all; the owner then asked for a live link to an open Unity Editor. This question
**supersedes Q310**. Four parts were asked together, so that the live link and
"save and write-back as one command" would agree.

**How live**

| | What it costs |
| --- | --- |
| **Refresh after a write** (recommended, **chosen**) | The open Editor on the linked project reimports right after a write-back. It happens once per write, and it is easy to test. |
| Refresh and show the clip | Also selects the clip's asset in Unity. Entering Play Mode was ruled out, because it changes the artist's Editor state and runs game code. |
| Live while drawing | Writes temporary assets into the game on every stroke, which skips the write-back's preview, checks and backup. Much bigger, and its own question. |

**Transport**

| | What it costs |
| --- | --- |
| **Unity's CLI, named commands only** (recommended, **chosen**) | `unity command menu "Assets/Refresh"`. There are no code strings and no paths spliced into C#, and nothing of Lightbox's is installed in the game. It refreshes the whole project rather than the written files. |
| The CLI with C# `eval` | Reimports exactly the written paths, but runs code Lightbox builds inside the artist's Editor. Unity itself gates `eval` as arbitrary code execution. |
| A Lightbox editor package | Works without Unity's CLI, but puts code of ours inside someone's game to install, version and maintain. |

Unity's CLI talks to an Editor through **Unity's own Pipeline package**
(`com.unity.pipeline`) in the game project. A game without it simply has no
connection. The owner's game already has it.

**When it is on**

| | What it costs |
| --- | --- |
| **On when found** (recommended, **chosen**) | No setting. When the CLI finds a ready Editor on the linked project, the write-back refreshes it and the result says so. Otherwise there is no line, no error and no UI, and nothing is written to the project file. |
| Per-project switch, off by default | Safer for a game the artist does not want touched, but one more thing to find. |
| Global preference, on | One Configure-window checkbox. |

**With "save and write-back as one command"**

| | What it costs |
| --- | --- |
| **The refresh follows the write** (recommended, **chosen**) | Unity is refreshed whenever files are actually written into the game, whichever command wrote them. The write-back's checks, backup and stop-on-conflict still run first, and a save that writes nothing touches nothing. |
| Only the explicit write-back | Saves never touch Unity. This keeps the two commands distinct, which goes against merging them. |

**Follow-up, asked 2026-12-03 after the sensitivity review: with Unity's Auto Refresh off**

| | What it costs |
| --- | --- |
| **Run anyway** (recommended, **chosen**) | The artist has just asked Lightbox to write into the game. A refresh also compiles any scripts waiting in the project, and in Play Mode that can stop play. Unity's CLI reports neither the preference nor Play Mode, so checking would need code sent to the Editor, which this question ruled out. |
| Skip in Play Mode | Only possible if the CLI's status reports Play Mode, which was not confirmed. |
| A switch | Reverses "on when found". |

The same day the owner approved adding `UnityEditorLink.cs` to
`SENSITIVITY.md`'s process allowlist, with an egress-inventory row like the
Claude CLI's.

All five went with the recommendation. Design: docs/DESIGN-unity-link.md,
*Refreshing the open Editor*.
