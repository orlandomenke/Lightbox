# Q307 · Krita's Inherit Alpha on import: live where a folder shape is exact, baked elsewhere — **answered 2026-12-01**

Raised by: checking the `.kra` importer against Krita's own renders of the
owner's files (Q306). Run-Idle came out with a hand drawn as a solid blob where
Krita showed it cut to the arm beneath: the layer has Krita's **Inherit
Alpha** (stored as `channelflags="1110"`, the alpha channel switched off), and
the first build of the importer did not read it.

What it blocks: opening Run-Idle, Jump and WallSlide faithfully. Inherit Alpha
is on 60 layers in 15 of the owner's files.

**What Lightbox can already say.** A folder's *shape* (Q215) carves every layer
above a chosen layer to the union of the layers from the folder's bottom up to
it, which is Krita's rule exactly when a group's inherit-alpha layers sit
together at its top. In the owner's files that is 9 groups of 46. In the other
37 a plain layer sits between inherit-alpha ones (flat, shade, line art,
highlight), and three are at the top level of the image, outside any group. A
folder shape would carve the plain layer too, and Lightbox's per-layer clip
reaches only the one layer beneath. Q215 chose one shape per folder over a
per-layer switch, for reasons of its own.

**Recommendation, and the answer: live where exact, baked elsewhere.**

- A group whose inherit-alpha layers are one run at its top, with a layer
  beneath, becomes a folder whose shape is the layer under the run. It stays
  live: paint added later stays inside.
- Every other inherit-alpha layer has the clip applied to its drawings at
  import: its coverage times the union of the visible layers beneath it in its
  group, at their opacities. A drawing held while the layers beneath it change
  is split into one drawing per change, and a combination that comes back
  reuses its drawing. These layers no longer keep new paint inside.
- The status line names which layers stayed live and which were baked.

*Alternatives declined:*

- *Bake every one.* One rule, but even the 9 exact groups lose their live clip.
- *Add per-layer inherit alpha to Lightbox.* Exact and live everywhere, but it
  reopens Q215 and is a feature of its own (record, compositor, Layers docker,
  MCP) that the importer would wait for.
- *Refuse it for now.* Four of the owner's animated files would not open.

**Measured after the change**, frame by frame against Krita's `mergedimage.png`:
Run-Idle went from a mean of 0.44 levels (0.45% of channels off by more than 8)
to 0.12 (0.18%). What is left is a one-pixel line along transformed edges and
Krita's onion skins, which its saved picture includes.
