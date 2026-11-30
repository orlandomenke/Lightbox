# Q303 · Whether a game folder may be on a network share — **answered 2026-11-30: local folders only**

Raised by: the sensitivity review of the Unity link's step 5a (Q300). A game
folder named as `\\host\share` — by a project file someone sent, or typed — is
resolved by `Directory.Exists` the moment the clips docker or the write-back
dialog looks at it, and on Windows that opens an SMB (or WebDAV) connection
authenticating with the artist's credentials: the familiar hash-capture route,
reached by showing a docker.

What it blocks: step 5a landing.

| | What it costs |
| --- | --- |
| **Local folders only** (recommended, **chosen**) | UNC, device (`\\?\`, `\\.\`) and mapped network drives are refused everywhere a game folder is taken, with a sentence saying why. Nothing connects out on its own. A studio keeping the game on a share maps a local copy or syncs it. |
| Allow, ask once | Network folders the artist picks are allowed; one that came from a file is never touched until confirmed, path shown, once per session. More reach, and a confirmation prompt that has to be right every time. |

## What was built

`GameFolder.Problem` decides it — fully qualified, not UNC or a device path, not
a network drive — and the link, the clips docker and the write-back dialog all
ask it before any file-system call on the folder. Since Q302 keeps the folder in
the artist's own settings, a shared project cannot supply one at all; the check
is the second wall.
