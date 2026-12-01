# Opening Krita files

How Lightbox reads a `.kra`, where each fact about the format came from, and
how each one was checked. Decisions: Q305 (what crosses), Q306 (testing on the
owner's files without publishing them) and Q307 (Inherit Alpha).

## Where the format knowledge came from

**From the owner's own files, not from Krita's source.** Every fact below was
read off files Krita 5.2 wrote (42 in the owner's drawings folder, and *The
Penitent*), and then checked by rendering the import and comparing it with the
`mergedimage.png` that Krita saves inside each file: its own picture of the
frame it was on when it saved (`<currentTime>`).

| Fact | How it was established | How it is checked |
| --- | --- | --- |
| A `.kra` is a zip; `maindoc.xml` holds the tree, top first | unzipping the files | every fixture |
| Pixel files: five header lines, then `x,y,LZF,length` per tile | reading the bytes | `KraReadTests`, the owner's files |
| A tile's first byte: 1 packed, 0 raw; unpacked it is planar BGRA, straight alpha | trying both orders against `mergedimage.png` | the Penitent matches to a mean of 0.002 levels |
| `.defaultpixel` fills what no tile covers (Krita's Background is that and nothing else) | the Penitent's Background has no tiles | `TheDefaultPixelFillsWhatNoTileCovers` |
| An animated layer's tiles sit at their own x,y **plus the keyframe's offset**; the layer element's `x`/`y` are ignored | three readings composited and compared: only this one matched; the others missed by whole drawings | the Penitent |
| A paint layer's masks are in a `<masks>` element; **a group's are in its own `<layers>` list**, beside its children | surveying where every mask in the owner's files sits | RunHeavy, Jump, WallSlide, Run-Idle |
| Inherit Alpha is `channelflags="1110"` | a layer that rendered unclipped in Run-Idle | Run-Idle |
| `currentTime` is the frame `mergedimage.png` shows | rendering every frame of Run-Idle against it: 21–23 (one held drawing) matched best | the local test renders that frame |
| `mergedimage.png` includes onion skins when they are on | red and green fringes in Jump's | why the local test's limits are not zero |

LZF is the public format, written from its definition.

## The transform mask's matrix

A static free transform mask is baked into the drawings (Q305, answer 1). Its
settings give an original centre, a transformed centre, scale, shear and a turn
`aZ`. The matrix is: centre the original on the origin, scale, shear (x by y,
then y by the sheared x), turn, and put it at the transformed centre.

**What is confirmed:** move and scale. All eight masks in the owner's files are
moves or a move with a slight scale, and four of the files render within the
limits below once group masks are read.

**What is not:** shear, the direction and units of `aZ` (radians, clockwise on
screen, as Qt and Skia turn), and `rotationCenterOffset` /
`transformAroundRotationCenter`, which the importer ignores. No file the owner
has turns or shears a mask. `AQuarterTurnTurnsTheWayKritaTurns` pins the
convention this was written to, not Krita's behaviour. The first file with a
turned mask should be added to the local test.

Perspective (`aX`, `aY`, or a non-affine flattened matrix) and the warp, cage,
liquify and mesh modes are refused by name.

## Inherit Alpha (Q307)

Live as a folder shape (Q215) where that is exact: a group whose inherit-alpha
layers are one run at its top, with a layer beneath. Everywhere else the clip is
baked: each drawing's coverage times the union of the visible layers beneath it
in its group, `1 − Π(1 − αᵢ·opacityᵢ)`. A drawing held while the layers beneath
change is split at each change.

Not exact, and accepted: where the coverage beneath is partial (an
anti-aliased edge), Krita's alpha lock keeps the destination's alpha, while a
baked drawing composited normally adds a little. Inside a **pass-through**
group the importer treats inherit alpha as it does in an isolated one; none of
the owner's files tells the two apart, so this is unverified.

## Checking an import against Krita

`KraImportTests.TheOwnersKritaFilesOpenAndMatchKritasOwnRender` runs on the
files named in `LIGHTBOX_KRA_SAMPLE` (`;`-separated) and is skipped elsewhere,
CI included; `LIGHTBOX_KRA_DUMP` writes both pictures out. Its limits, mean
under 0.3 levels and under 0.3% of channels off by more than 8, were set by
breaking it on the owner's files:

| Import | Mean | Channels > 8 |
| --- | --- | --- |
| Jump, group mask missed | 1.105 | 1.097% |
| RunHeavy, group masks missed | 2.831 | 6.766% |
| Run-Idle, Inherit Alpha unread | 0.444 | 0.447% |
| Penitent | 0.002 | 0.000% |
| Run-Idle | 0.117 | 0.177% |
| WallSlide | 0.091 | 0.202% |
| Jump | 0.132 | 0.209% |
| RunHeavy | 0.070 | 0.223% |

## Cost

Profiled on Run-Idle (253 drawings, 2000×1000), summed across workers, before
the changes: PNG encoding 72 s, drawing each decoded canvas onto a
premultiplied one 20 s, decoding tiles 2.4 s. Now tiles are premultiplied as
they are placed (no draw unless a mask moves the layer), PNGs are encoded with
the Sub filter at zlib level 6 (on the owner's drawings, the same size as
Skia's default in a third of the time), and every drawing in the file is one
parallel list, up to eight at a time and fewer on a large canvas.

| File | Before | After |
| --- | --- | --- |
| Penitent (11 drawings, 2000×2160) | 2.4 s | 0.6 s |
| Run-Idle | 13 s | 8.4 s |
| RunHeavy (2736×1728) | 87 s | 29 s |

The read runs on a worker under the opening cover, so the window stays drawn
and takes no edits until the document arrives.

## Bounds

Every length is bounded on its own (canvas, entry inflate, tile count, LZF both
ways, nesting, keyframe time), and the sum is bounded too: at most 4,096 paint
layers, 2,000,000 cels (layers × frames) and 16 G pixels decoded across the
import, all checked before any drawing is decoded. See `KraHostileInputTests`.
