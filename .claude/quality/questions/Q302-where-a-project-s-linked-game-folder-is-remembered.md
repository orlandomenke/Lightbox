# Q302 · Where a project's linked game folder is remembered — **answered 2026-11-30: on this machine only**

Raised by: the sensitivity review of the Unity link's step 5a (Q300,
`docs/DESIGN-unity-link.md`). The design put `gameLink: { engine, root }` on the
project manifest with the root "stored as given" — an absolute path such as
`C:\Users\<name>\…\MyGame`. A project committed to a game's public repository,
or sent to a client, would publish the artist's account name and folder layout;
and a project someone else sent could name any folder, including a network
share (Q303), which Lightbox would then resolve on its own.

What it blocks: step 5a landing (the review's one blocking finding rode on it).

| | What it costs |
| --- | --- |
| **This machine only** (recommended, **chosen**) | The folder lives in the artist's own settings, keyed by project id; the project file records only that it draws for a Unity game. A shared project leaks no path and cannot point anywhere. A teammate links their own copy once per machine. Linking no longer has to save the project, so it cannot commit unsaved documents as a side effect. |
| Relative to the project | Portable when the game sits beside the project; still an absolute path, still a leak and still a network risk when it does not. |
| In the project, as designed | Simplest. Keeps the leak, and the network refusal has to carry the whole defence. |

## What was built

`AppSettings.GameLinks` maps a project id to its game folder on this machine;
`ProjectManifest.GameLink` holds only the engine — absent until a game is
linked, so an unlinked project's file is unchanged. Without a project the link
lasts the session, as before. A project whose file says it draws for a Unity
game but which has no folder on this machine shows "link your copy".
