# Q308 · How the Unity link's end-to-end test gets its game and drives Lightbox — **answered 2026-12-01: Unity builds the fixture; Lightbox runs in-process**

Raised by: the end-to-end test of the Unity link (Q300, step 5b's follow-up),
which drives a real Unity Editor through Unity's live CLI and Lightbox through
its MCP tools. Two things had to be settled before it could be built, and both
were asked.

What it blocks: the test itself.

## Where the Unity project comes from

| | What it costs |
| --- | --- |
| **Built by Unity, outside the repository** (recommended, **chosen**) | The test creates a bare project once under `%LOCALAPPDATA%\Lightbox\unity-e2e`, and on every run the live Editor makes the sheet, slices it with pivots and keys the clip (`UnityE2E/MakeFixture.cs`). Nothing Unity-made enters a public GPL repository, and the files under test are Unity's own output rather than our idea of it — which is what found the importer's colour bleed on the first run. First run costs a few minutes of import. |
| Committed to the repository | A hand-written `Assets/` and `ProjectSettings/` in `tests/`. Faster first run, but Unity-format files in the repository, and hand-written YAML proves less than Unity's. |

## How Lightbox runs and the game gets linked

| | What it costs |
| --- | --- |
| **In-process, headless** (recommended, **chosen**) | One `[AvaloniaFact]` in the App suite: the link through the Game clips docker's own `Link`, the agent's half through the `LightboxTools` methods over a private pipe to a real `IpcServer`, the write through the *Write back to game* dialog's own `Preview` and `WriteBack`. Does not prove the window and its menu. |
| The real app as a process | Launch the built app, seed the link in a throwaway settings file, drive the stdio MCP server, press the menu by UI automation. Truer, but synthetic input is unreliable here and the MCP server would need a configurable pipe — roughly two to three times the work, and flakier. |

## What was built

`UnityLinkEndToEndTests` and `UnityLinkEndToEnd.Unity.cs`, run by
`python3 scripts/unity_e2e.py`; docs/DESIGN-unity-link.md, "The end-to-end
test". The only product change is `PipeBridge.PipeNameOverride` — internal and
async-local, so a test's MCP calls reach its own server and never the artist's
Lightbox.

Also asked along the way: the machine's Unity CLI was 1.0.0-beta.5, which
cannot send grouped Editor commands such as `script eval`. The owner agreed to
update it to 1.1.0 with Unity's installer; the test now refuses (skips) on a
CLI older than 1.1.
