# src/Lightbox.App/Views/MainWindow.axaml

budget: 4452

## Why it is here despite being XAML

`HOTSPOTS.md` puts it at the top of the risk table — 4,188 lines, 53 commits,
and no test file that exercises it directly. It is the largest unguarded surface
in the repository, so the least it can do is stop growing.

Buttons and menu items have no partial to live in — XAML cannot be split the way
the code-behind was — and a toolbar that hides tools to satisfy a line count is
the tail wagging the dog. That is why this budget moves more than the others.

## Why it has moved

Newest last. Both sides of a merge keep their entry — taking one deletes the
other's reason and leaves a number nobody can account for.

- **4,188 → 4,273** (2026-08-13), re-seeded on top of 52 commits of `main`. That
  growth is main's, not a branch's.
- **4,273 → 4,306 → 4,314** (2026-08-13): the construction-guide, guide-set and
  volume-check menu entries.
- **→ 4,326** (2026-08-14): the Bone tool's toolbar button.
- **→ 4,270** (2026-08-14), re-measured on the merged tree. Three independent
  changes met here: the onion bar was extracted to `OnionBar.axaml` (−71), the
  `TimelineRuler` element gained one attribute (+1), and the bone tool's options
  bar arrived as `BoneOptionsBar.axaml` leaving one hosting line behind (+1).
  Measured alone the last two wanted 4,327 and 4,271; taking either on the merged
  tree would bank the extraction's slack as permanent headroom, which is the one
  thing a ratchet must not do.
- **→ 4,273** (2026-08-14): the layer docker's drag-and-drop wiring — two pointer
  handlers on the row template and three `DragDrop` attributes on the
  `ItemsControl`. Event attributes live on the element they handle; the handlers
  themselves went to `MainWindow.Workspace.cs`. Measured alone that wanted 4,275,
  and 4,275 would have banked two lines of the other branch's slack as headroom
  nobody had earned. +4 over main, which is the size of the change.
- **→ 4,276** (2026-08-14): the past-the-end cel's hatch (Q89) — one setter and
  its two-line reason. The brush itself is in `Palette.axaml`, where the colour
  system lives; only the style selector has to be here, because a selector cannot
  live anywhere else. Measured alone that wanted 4,272, against a main that had
  not yet taken the drag wiring above.
- **→ 4,306** (2026-08-14): the X-sheet's *Delete column* menu entry and its
  tooltip (Q88). A menu item has nowhere else to live — the handler it calls is
  in `MainWindow.Timeline.cs`, and the command it reaches is in the view model.
- **→ 4,306** (2026-08-14): the layer docker's link menu (Q90) — the *Linking*
  and *Follows the rig* flyouts, the same case as the entry above it. The bracket
  that shipped beside them did **not** raise it: that is self-contained chrome, so
  it went to `LinkBracket.axaml` and cost one hosting line instead of fourteen.

- **→ 4,222** (2026-08-14): the guide options, which came *down* from 4,306
  rather than up. The new options went into two `UserControl`s and the Select
  tool's quick-bar group followed them out unchanged; the lines this leaves
  behind are the references to the three. A feature that needed room in a
  budgeted file buying it by extraction is the mechanism working as designed.

**Five raises and lowerings have met on this number now, and it is none of
theirs — it is the merged tree's.** That is the rule this file's header states, and it is the one these
conflicts keep testing. Taking any branch's figure banks the others' slack as
headroom nobody earned; taking one side's *comment* deletes another's reason and
leaves a number nobody can account for. So every reason above stays, and
`ratchets.py remeasure` supplies the figure.
- **→ 4,251** (2026-08-16, B221): one line, and it is the whole cost of a new
  options bar. `LineOptionsBar` is a `UserControl` for the reason
  `BoneOptionsBar` and `GuideOptionsBar` are — the feature's thirty lines live in
  their own file — so what lands here is the single `<views:LineOptionsBar />`
  that puts it in the strip. A budget that refused this would be refusing the
  registration rather than the code, which is the opposite of what it is for.
- **→ 4,391** (2026-08-16): +140, and every line of it is markup shape rather
  than new surface. The icon set replaced the glyph buttons: a button whose
  face was a one-character `Content` attribute now carries a `<Path>` child
  (two for the stateful pairs — play/pause, the collapse chevrons), which
  costs two to five lines per button across some fifty buttons and adds no
  control, no handler and no binding that was not already there. The next
  extraction should still come out of this number; the raise only prices the
  shape the same buttons now have.
- **→ 4,405** (2026-08-16, B230/B231): +14 for the reference board's two
  always-present entry points — the View menu item and the Sheets docker's
  **Board…** button, which is B231's fix and has to be markup — and the
  workspace menu's tooltips saying what save, save-as and reset now actually
  do (B230).
- **4,405 → 4,416** (2026-08-17, Q88): +11 for the two reference locks on the
  canvas shortcut bar and the *Locked* checkbox in the Reference sheets docker.
  The standing note above applies unchanged — a button has no partial to live in
  — and the owner asked for these on the bar by name: locking is what an artist
  reaches for the instant a reference is where they want it, and the pointer is
  already on the canvas.
- **4,416 → 4,428** (2026-08-17, Q110): +12 for the Navigator docker and its
  View-menu entry. The standing note applies — a panel's markup and a menu item
  have no partial to live in — and the panel itself is nine lines because the
  drawing is a control (`NavigatorView`) rather than markup.
- **4428 → 4434** (2026-08-18), the X-sheet's *Drawing from pose* item. Six
  lines: the item, its visibility binding, a tooltip and the two-line comment
  saying why it is absent rather than disabled without a rig. The command
  already existed in the bone options; this is the second surface, and the
  owner asked for it on the sheet because that is where an artist working a
  cycle is looking. There is nowhere else for a menu item to live.
- **4434 → 4440** (2026-08-19), the effects window's menu item. Six lines: the
  item, its tooltip and the four-line comment saying why it is a window rather
  than a docker. It is the *whole* markup cost of the feature — the window is a
  file of its own, the view model is two more, and `MainWindow` gains a menu
  item, a shortcut case and one field. A budget that refused this would be
  refusing the registration rather than the code, which is the opposite of what
  it is for.
- **4440 → 4450** (2026-08-19), the effects menu. Ten lines and a net +4 over the
  entry it replaces: the owner asked for `Effects ▸ Fluid effects…` rather than
  a line under View, so the item moved into a top level of its own with the
  eight-line comment saying why. It is a top level rather than a View entry
  because View is where you say what you want to *look* at and everything here
  changes what is *in* the document — and because more of these are coming
  (goo, water, style inference), each of which would otherwise be another orphan
  among the dockers. A menu has nowhere else to live; the standing note above
  applies unchanged.
- **4434 → 4514** (2026-08-19, Q128): +80 for three menu surfaces, none of
  which has anywhere else to live. Undo and redo at the top of **Edit** (6
  lines plus the note on why the gesture text is literal); the two crops on
  **Image** (11); and a new top-level **Select** menu (44) gathering the seven
  marquee commands that until now existed only on keys — All, Deselect,
  Invert, Grow, Shrink, Delete contents, Fill with background. The commands
  themselves already existed in the view model and the crop's own logic went
  to `MainViewModel.Crop.cs`; what lands here is registration, which is the
  one thing a budget must not refuse. The comments are the larger half of the
  raise and are the part that says which entries are deliberately *not*
  disabled and why — a reader who deletes that reasoning re-derives B168 and
  B173 the hard way.
- **4514 → 4540** (2026-08-19): +26 for the undo-history docker's row density,
  asked for alongside the menu above. Two setters and the comment saying why
  they have to exist: a `ListBoxItem` takes the Fluent theme's own padding
  unless something overrides it, which made these rows half again as tall as a
  layer row for no reason anybody chose. The Project docker already carries the
  identical pair — the third copy of a two-line style is the point at which it
  should become a class in `Density.axaml`, and the next panel that needs it
  should do that rather than paste it again.
- **4540 → 4554** (2026-08-19, Q128): +14 for the Crop tool's rail button and
  the one line that hosts its options bar. The button is the tool's only
  permanent surface and a `ToggleButton` has no partial to live in; the bar
  itself is `CropOptionsBar.axaml`, the trade `BoneOptionsBar`,
  `GuideOptionsBar` and `LineOptionsBar` each made, so a bar with a readout and
  two buttons costs one line here instead of fifteen. The overlay went to
  `CropOverlayPainter`, the drag math to `CropSession`, and the pointer wiring
  to `CanvasControl.Crop.cs` — what is left in this file is registration, which
  is the one thing a budget must not refuse.
- **→ 4,570, remeasured on the merged tree** (2026-08-19). Two branches raised this
  number from 4,434 at once and neither figure is right for the tree they now
  share: the effects menu wanted 4,450, the crop and menu work wanted 4,554, and
  taking either would bank the other's growth as headroom nobody earned. Every
  reason above stays — deleting one leaves a number nobody can account for —
  and `ratchets.py remeasure` supplies the figure, which is the one moment that
  script exists for.
- **4434 → 4440** (2026-08-18), the timeline's *Bones* toggle. Six lines: the
  checkbox, its visibility binding, a tooltip and the three-line comment saying
  why per-bone rows are off by default. The armature's summary row costs no
  XAML at all — it is a `TrackRow` the view model projects — so this is the
  whole UI cost of the pose track.
- **→ remeasured again on the merged tree** (2026-08-19). Same situation one
  merge later: the *Bones* toggle above was raised to 4,440 on its own branch
  from the same 4,434, so it is a third claim on that number and its six lines
  are additional to everything the remeasure before it counted. Its reason
  stays, the figure comes from `ratchets.py remeasure`.
- **4,576 → 4,712** (2026-08-20): +136 for menu mirroring — the Layer and
  Animation top-level menus, Edit ▸ Transform, and the View menu's six view
  transform entries. Every command already existed in a docker, a bar or a
  context menu; what lands here is registration, which is the one thing a
  budget must not refuse (Q128's precedent). Photoshop and Krita both mirror
  their panels' verbs in the menu bar, and Krita's one exception — animation
  ops living only in the timeline docker — is its most-cited papercut; an
  animation-first application should not repeat it. The comments carry the
  which-half-stays-in-the-docker reasoning and are the larger part of the
  raise.
- **4,576 → 4,586** (2026-08-20, Q84): +10 for the Scene panel's two entry
  points — its Docker host (the panel itself is `ScenePanel.axaml`, the
  `BoneOptionsBar` trade again) and its View ▸ Dockers checkbox. Registration,
  which is the one thing a budget must not refuse.
- **→ 4,722, remeasured on the merged tree** (2026-08-20). The two raises
  above left the same 4,576 on parallel branches — the menu mirroring wanted
  4,712, the Scene panel wanted 4,586 — and taking either would bank the
  other's growth as headroom nobody earned. Both reasons stay, and
  `ratchets.py remeasure` supplies the figure, which is the one moment that
  script exists for.
- **→ 4,726** (2026-08-20): the character library's picker button on the
  project panel (Q138). One button, four lines — the flyout it opens is built
  in `MainWindow.ProjectFiling.cs` where it can live in a partial, which is
  why the entry point costs four lines and not forty. Registration again: an
  import nobody can reach is not a feature.
- **4,726 → 4,771** (2026-08-21, Q143): +45 for the variant surfaces on the
  project docker's row — the Variant submenu (the Glyph menu's entry pattern,
  which needs its template and style inline), the two override gestures
  beside Duplicate, and the viewed-variant badge in the row's right column.
  All of it is the row template's own flyout and markup, which has no partial
  to live in, and the comments carry the why (view state, the Duplicate
  parallel, the badge's reason to exist). Registration: a variant nobody
  could view was the whole defect this lands to fix.
- **4,771 → 4,774** (2026-08-22, Q144): the rig menu's *Clear direction here*.
  Three lines — item, handler wiring and tooltip — and it is the way back to
  null for an anchor's direction: absent-until-used only holds if unused is
  reachable again. A menu item has nowhere else to live.
- **4,774 → 4,821** (2026-08-22, Q147/Q148): layer masks and clipping — the
  row's Mask submenu (seven items, tooltips carrying the two add workflows),
  the clip/release pair, the mask chip and the clip bar on the row template.
  Menu items and template elements have nowhere else to live, which is this
  budget's stated exception; everything that could leave did — the chip and
  bar *styles* went to `Controls.axaml` beside `.selected`, and the smudge
  backdrop's code growth went to `MainViewModel.Rendering.cs` instead of the
  main file.
- **4,821 → 4,831** (2026-08-22, Q151): the effects docker's registration —
  the Window-menu checkbox and the `Docker` host wrapping
  `EffectsPanel.axaml`, the Scene panel's own pattern. The panel and its
  view model are files of their own; these ten lines are the wiring that
  cannot be.
- **4,831 → 4,842** (2026-08-22, Q151): *New adjustment layer* on the layer
  row's menu — the art-director's discoverability finding: Photoshop puts
  this gesture at the foot of the Layers panel, so an artist who knows it
  looks here first. A pointer to the effects docker's own command, not a
  second copy; menu items have nowhere else to live.
- **4,842 → 4,875** (2026-08-24, Q158): the layer row's *Layer style* submenu
  (five styles, the toggle pair and *Edit effects*, all pointers to the
  effects docker's commands) and the fx chip beside the mask chip. Menu items
  and row-template elements have nowhere else to live — the chip's *styles*
  went to `Controls.axaml` beside the mask chip's, and every handler is in
  `MainWindow.Layers.cs`.
- **4,875 → 4,877**, for the `Save as image…` menu item. Two lines, and they buy
  the only route to a feature: the command is registered in `ShortcutMap` and
  dispatched from `MainWindow.CanvasViewTools`, so without a menu entry it exists
  and is invisible to anybody who has not learned the key. The handler and the
  file-picker work went into a new partial (`MainWindow.ImageSave.cs`) rather than
  `MainWindow.axaml.cs`, which is itself at budget. Restated against the merged
  baseline: measured alone this branch wanted 4,776, which was 4,774 + 2 against a
  `main` that had since moved by 101 lines — taking that number would have reported
  `main`'s growth as a violation.
- **4,875 → 4,892** (2026-08-24, Q161): +17 for the line clipboard's three
  entries on the **Select** menu — copy, cut and paste of the selected lines —
  and the six-line comment saying why they are here and not beside the cel's
  identical three words on Animation. They act on the *selection*, so they
  belong on the menu that names it; the two sets share Ctrl+C/X/V, which is
  exactly the ambiguity the comment exists to settle for the next reader.
  Registration, which this budget's standing note says it must not refuse.
  Measured after two economies rather than before them: the entries are
  `Command` bindings rather than `Click` handlers, which costs nothing here and
  removed nine lines from `MainWindow.Timeline.cs` — and it is what keeps them
  visible to `MainMenuShapeTests`, which holds every Select entry to reaching a
  command. The feature's own 350 lines are in `StrokeClipboard.cs` and
  `MainViewModel.StrokeClipboard.cs`; these seventeen are the whole markup cost.
- **→ remeasured on the merged tree** (2026-08-24). The two raises above both
  left 4,875 on parallel branches — the image save wanted 4,877, the line
  clipboard 4,892 — and neither figure is right for the tree they now share:
  taking either banks the other's growth as headroom nobody earned. Both reasons
  stay, because deleting one leaves a number nobody can account for, and
  `ratchets.py remeasure` supplies the figure. This is the one moment that
  script exists for.
- **4,875 → 4,858** (2026-08-24): the text tool. Its rail button and options bar
  needed eleven lines, so the Fill tool's options — thirty lines of pure
  bindings, the exact shape `GuideOptionsBar` and the rest already have — became
  `FillOptionsBar.axaml`. The feature paid for itself and left seventeen behind.
- **→ remeasured again, now three ways** (2026-08-24). The text tool is the
  third branch to leave 4,875, and it is the one that came *down* — so on the
  merged tree none of the three figures is right and the direction of the error
  differs by pair. The image save wanted 4,877 and the line clipboard 4,892,
  each blind to the other's menu entries; the text tool wanted 4,858, which was
  4,875 less its own extraction and would swallow both. Every reason above
  stays and `ratchets.py remeasure` supplies the figure. Worth noting for the
  next branch that meets this file: an entry that *lowers* the budget is not
  exempt from the rule — it is the case where taking one side silently discards
  another branch's growth rather than banking its slack, which is the same
  mistake wearing the other face.
- **4,877 → 4,882** (2026-08-25, B308): +4 for the text tool's two missing
  surfaces — the Tool options docker's text section and the second half of its
  quick-bar group. Four lines, and they are the whole markup cost of a bug that
  made the tool look unfinished: the options existed and an artist could not
  reach them, because the group was one atomic control that the OverflowBar
  parked past its right edge at every ordinary window size. The panel and the
  bar are `UserControl`s in their own files, the layout fix is in
  `OverflowBar.cs`, and what lands here is registration — which this budget's
  standing note says it must not refuse.
- **4,882 → 4,886** (2026-08-26): the frame capture's two Help entries — arm
  recording, and write the recorded frames out. Four lines, which is two
  elements at two lines each; the reasoning that would have made it twelve is
  in `OnToggleFrameCapture` and `OnWriteFrameCapture` in
  `MainWindow.Workspace.cs`, where a reader chasing this behaviour ends up
  anyway and where a doc comment is worth more than an XML one. A menu item has
  nowhere else to live, which is this file's standing exception; the same
  change's view-model property did have somewhere — it went to
  `MainViewModel.Rendering.cs` and left that ratchet untouched at 611.
- **4,886 → 4,891** (2026-08-28): **Edit ▸ Break symbol link** — the menu item
  that finally gives `BreakLink` an address. Five lines: a two-line comment and
  a three-line `MenuItem`. It is grouped with Transform and reuses that block's
  separator rather than opening one of its own, which is the line this change
  did not have to spend.
  The reasoning that would have made it twelve is in `BreakSelectedLink` in
  `MainViewModel.Symbols.cs` and in the S4 correction in `ROADMAP.md`, which is
  where a reader chasing *why a built and tested command was unreachable for
  two years of merges* ends up anyway. A menu item has nowhere else to live —
  this file's standing exception — and it is the exact case the exception is
  for: the feature existed and the missing five lines were the whole of what
  kept an artist from it.

- **4,891 → 4,907** (2026-09-04): the **Skeleton** menu — Q181's rig library.
  Sixteen lines for four verbs an artist cannot otherwise reach: pull a saved
  skeleton from the sets this drawing is offered, open the set editor, and the
  three-way choice of what decides a pulled skeleton's size.
  It is the standing exception again, and deliberately the *cheap* half of it.
  The submenu reuses the `ScopeMenuEntry` item template the guide-set pull
  already defines rather than inventing a second one, the three size options
  are plain radio items with no block of their own, and every word of the
  reasoning — why heads rather than a percentage, why "the size it was saved"
  has to exist, why a bound skeleton refuses the pull — lives in
  `ArmatureFit`, `MainViewModel.RigSets.cs` and Q181, which is where a reader
  asking *why* ends up regardless.
  The lesson being paid for here is the guide sets': a record, a resolver and a
  share menu shipped with nothing that could feed them, and the whole chain was
  reachable only from tests until somebody noticed. Sixteen lines is what it
  costs not to repeat that.

- **4,907 → 4,912** (2026-10-07): **Copy layer / Paste layer** on the layer docker's
  row menu and on the X-sheet's layer names. Seven lines over main (4,905): two
  menu items on the row, and a three-line menu on the name button. Menu items
  have nowhere else to live — this file's standing exception — and the feature
  was asked for in exactly those two places. Everything else (the clipboard,
  the focus routing for Ctrl+C/V, the refusal across documents) is in
  `MainViewModel.LayerClipboard.cs` and `MainWindow.Workspace.cs`.
- **→ 4,917** (2026-10-07, Q199), measured on the tree merged with the layer
  clipboard above: the cage warp's two controls on the Transform options page —
  the *Cage* toggle beside *Perspective* and *Bands*, and a *Grid* row (2–6 cells
  a side) laid out like *Scope* and *Sampling*. +5 over main, which is the size
  of the change: the first draft cost 12 lines, and each control went to one
  line like its neighbours with the comment moved to Q199. Measured alone on its
  branch it read +3, because the budget it started from had two lines of slack
  the layer clipboard has since spent.
  The gizmo half of the same change bought its room in `CanvasControl.cs` by
  extraction instead (the grid-mode dispatch moved to
  `CanvasControl.TransformCage.cs`), which is possible there and is not for a
  button that has to sit on the page an artist finds it on.
- **4,917 → 4,894** when the X-sheet's cel styles (`Button.cel` and its role,
  hatch, current and selected states) moved whole to `Styles/XsheetCells.axaml`,
  included from the window's own styles so their precedence is unchanged. It
  paid for the two *Insert blank keyframe* menu lines, which have to sit on the
  Animation menu and the cel menu where an artist looks for them.
- **→ 4,887** (2026-10-07): File ▸ Recover unsaved work… (B394) — one `MenuItem` line, its handler in `MainWindow.Projects.cs` beside the startup offer it repeats. The reason it is there lives in the dialog's own header comment rather than beside the item, which kept the change to the one line a menu entry cannot avoid.
- **4,887 → 4,428** (2026-10-07, Q211): the brush's five pages left the Tool
  options docker for the brush editor (`Views/BrushEditor.axaml`), a popup from
  the bar's gear — Krita's split. What stayed is how a paint tool behaves
  (smoothing, the pen, anti-aliasing), forty-odd lines in place of five hundred.
- **→ 4,431** (2026-10-08): folder shapes (Q215) — one row-menu item, whose header the row words for what a click will do so keeping and releasing share it, and one hosting line for `ShapeBracket.axaml`, which carries the bracket and the warning chrome off the window as `LinkBracket.axaml` does. +3 over main's 4,428, which is the size of the change; measured alone on the old tree it was 4,887 → 4,890.
- **→ 4,434** (2026-10-08): Edit ▸ Transform ▸ *Every frame of this layer* (Q216) — one `MenuItem`, three lines in the shape of its neighbours, handler in `MainWindow.Transform.cs`. The Scope combo's artist-readable names cost nothing: they are a `DisplayMemberBinding` on the existing element rather than an item template, which is what took the branch from +9 to +3. +3 over main's 4,431, the size of the change.
- **→ 4,439** (2026-10-08): the ramp's row on the Transform page (Q216) — a `DockPanel` holding the *Ramp* label, its check box and the ease picker, five lines — the label is its own `TextBlock` in the label column like *Scope* and *Sampling*, which the ui-critic asked for over a check box standing in that column, shown only while the session can ramp. The ease names are a `DisplayMemberBinding`, not a template. +5, the size of the change.
- **→ 4,440** (2026-10-09): *Same as parent* on a folder's colour menu (Q226) — one `MenuItem` beside the six colours it is the alternative to. The wash itself costs the window nothing: it is a style on the row's container in `Styles/LayerRows.axaml`, put there so the row's own fills draw over it.
- **→ 4,441** (2026-10-09): folders on the X-sheet (Q227) — the list takes two templates where it had one, which is the one extra line: `<DataTemplate x:DataType="vm:SheetFolderRow"><views:XsheetFolderRow /></DataTemplate>`. The row itself, its chevron and its strip of marks are `Views/XsheetFolderRow.axaml`, off the window as the link and shape brackets are.
- **→ 4,446** (2026-10-09): pinning rows to the Timeline and the X-sheet (Q227) — five lines, each a control that has to be where an artist looks for it: the *Pinned only* switch on the Timeline's bar and again on the X-sheet's, and *Pin to timeline* on a layer's menu, a folder's menu and the X-sheet's layer-name menu. All five bind straight to a row or the view model, so there is no handler behind any of them; a folder's pin on its sheet row is in `XsheetFolderRow.axaml` and costs the window nothing.
- **→ 4,448** (2026-10-09): opening a document off the UI thread (Q229) — two hosting lines, `<views:OpeningTabs />` in the tab strip and `<views:OpeningCover />` over the canvas, which carry the pending tab and the canvas's cover off the window as the brackets do. The menu's *disabled while opening* is an attribute on its existing line, and the strip's wrapping panel sits on the lines it wraps. +2, the size of the change; the first version inlined both and was +32.
- **4,448 → 4,423** (2026-10-13): the AI bar moved to `AiBar.axaml` when Q261 gave
  AI Inbetween a directions menu, which would otherwise have grown this file. The
  bar's three sizes went onto tokens on the way (`SizeIcon9`, `SizeIcon10`, the new
  `SizeAiBusyBar`), so the literal budget drops 251 → 248 with it.

- **4,423 → 4,433** (2026-10-15): the *Mark as* submenu, in the X-sheet cel menu and the Animation menu (five lines each). Re-marking a drawing's role used to hide behind *Insert frame*; once Insert started adding a drawing after the hold, it needed its own item. Menu items have nowhere else to live, and the handlers went to `MainWindow.Timeline.cs`.
- **→ 4,434** (2026-11-27): Animation ▸ *Accept suggested matches* — one `MenuItem` line beside *Match lines between keys*, whose matches it accepts; the command lives on the view model (`MainViewModel.Matches.cs`). The branch alone was 4,431, under budget; the line cleaner reached 4,433 on main first, so the merge is the one line over.
- **→ 4,437** (2026-11-30): the *Write back to game…* File-menu item (Q300,
  step 4) — one element, its click, its enabling binding and its tooltip, beside
  *Export for a game engine…*. The handler went to `MainWindow.ProjectFiling.cs`
  and the dialog to its own `GameWriteBackDialog.axaml`; +3 over main, the size
  of the item.
- **→ 4,443** (2026-11-30): the *Game clips* docker (Q300, step 5) — its two-line
  Window ▸ Dockers checkbox and its four-line host in the panel pool, the same
  shape as the Effects docker beside it. The panel itself is its own
  `GameClipsPanel.axaml` on `GameClipsViewModel`; +6 over step 4, the size of
  the registration.
- **→ 4,450** (2026-12-01): the *Motion* docker (Q305) — the same six lines of
  registration the Game clips docker took (a two-line checkbox, a four-line
  host), plus one line on the timeline ruler binding the active layer's key
  marks. The panel is its own `MotionPanel.axaml` on `MotionPanelViewModel`.
- **→ 4,452** (2026-12-02): File ▸ *Slice game sheet…* (Q309) — one menu item
  and its tooltip, two lines; a menu item has nowhere else to live. Why it is
  not gated like *Write back* is said on its handler in
  `MainWindow.ProjectFiling.cs`, not here, and the dialog is its own
  `GameSheetSliceDialog.axaml`.
