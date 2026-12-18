# Q322 · Folder changes made on disk: how far does the project follow them? — **answered: all the way, folders and Lightbox files only**

Raised by: the owner's report of 2026-12-18 — "If I create folders in the project
folder, show them in the project docker and window. If I delete or move folder
(incl files) update the docker and project window."

What it blocked: `ProjectDiskSync`. Until it, the manifest was the record and the
disk a mirror only Lightbox wrote — a folder made in Explorer never appeared, a
deleted one stayed as a *not on disk* row that the next save recreated, and a
moved file was moved back by the save.

**Answered 2026-12-18, both as recommended:**

1. **Something deleted on disk leaves the project.** An open tab of a deleted
   drawing stays open, with its drawing, as a document never saved. The
   alternative was to keep the row as *not on disk* (B76's answer), which is what
   the docker did — and what the report was about: a deletion the artist meant
   then needed doing twice. The cost of the answer is a branch switch or a sync
   tool emptying a folder and the project following it; the files are where git
   or the sync tool left them, and the open tabs keep what was open.
2. **Folders and `.lightbox.json` documents are imported; other files are not.**
   The project has no row for an image or a text file, so importing them would
   mean inventing one. Moves on disk are followed, and open tabs follow the file.

**Two limits that are not preferences, recorded so they are not mistaken for
oversights:**

- Only what Lightbox has *seen* on disk can be taken for deleted. The project
  window adds folders to the manifest and they reach disk at the next save, so a
  refresh in between would otherwise throw away a folder the artist just made.
- Changes made while the project is closed are not followed: what went missing
  then still says *not on disk*. Seeding "seen" from the whole manifest on open
  would follow them too, at the risk of treating a write that failed at the last
  save as a deletion. Worth revisiting if the owner asks for it.
