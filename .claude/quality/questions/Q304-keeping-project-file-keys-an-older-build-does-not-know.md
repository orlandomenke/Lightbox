# Q304 · Keeping project-file keys an older build does not know — **answered 2026-11-30: keep them**

Raised by: the sensitivity review of the Unity link's step 5a (Q300). A
document already carries keys a newer build wrote (Q230), but the project
manifest did not: an older build — the owner's deployed build can lag `main` by
hours — opens a project, shows no newer-build warning because the version did
not change, and its next save drops every key it does not know. True of every
optional project setting so far; `gameLink` made it visible.

What it blocks: nothing in step 5a; it is a property of every manifest key.

| | What it costs |
| --- | --- |
| **Keep unknown keys** (recommended, **chosen**) | A catch-all on the manifest, as documents have, so an older build's save carries a newer build's keys through untouched. One small change in Core, and every future setting benefits. |
| Bump the version | Older builds warn before opening. Every new key becomes a version event. |
| Leave it | An artist re-sets whatever an older build dropped. |

## What was built

`ProjectManifest.Unknown` (`[JsonExtensionData]`), with a test that a key the
model does not know survives a load and a save.
