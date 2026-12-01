# Q306 · Testing the Krita importer on the owner's own file without publishing it — **answered 2026-12-01**

Raised by: building the `.kra` importer (the roadmap item *Open a Krita file,
animation included*, decided in Q305). The owner asked for their own Krita file,
*The Penitent*, to be the test case.

What it blocks: where that test lives, and whether CI ever sees the file.

The repository is public (GPL-3.0), so committing the file publishes the drawing
under the repository's licence, and adds its 590 KB to history for good.

**Recommendation, and the answer: local only.** The file stays out of the
repository. `KraImportTests.TheOwnersKritaFileOpensAndFrameZeroMatchesKritasOwnRender`
runs where `LIGHTBOX_KRA_SAMPLE` points at a `.kra`, and is skipped everywhere
else, CI included. Small fixtures written in code (`KraFixture`) cover the same
cases on CI: holds, clones, blank keyframes, offsets, default pixels, folders,
transform masks and every refusal.

*The alternative declined:* commit it as a fixture, so CI checks the real file on
every push. *Cost of the choice:* CI checks the format as the fixture writer
understands it, not the owner's file. The local test is what keeps the fixture
writer honest, so it should be run after any change to the reader:

```powershell
$env:LIGHTBOX_KRA_SAMPLE = "$HOME\Downloads\ThePeniten.kra"
dotnet test tests/Lightbox.App.Tests -c Release --filter "FullyQualifiedName~KraImportTests"
```

On 2026-12-01 it opened in 2.4 s (2000×2160, 36 frames at 24 fps, two animated
layers of six keyframes), and frame 0 matched Krita's own `mergedimage.png` to a
mean of 0.002 levels and a worst pixel of 2.
