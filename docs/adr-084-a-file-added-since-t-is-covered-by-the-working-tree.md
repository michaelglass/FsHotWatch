# ADR-084: a file added since T is covered by the working tree

**Status:** accepted (2026-12-01). Narrows the box baseline's coverage guard (AUTOMATION-1793,
`BoxBaseline.covers`) for one case; complements ADR-082.

## Context

A box baseline vouches for a project at restart only while the T to T' diff sees every input
its K_P content labels digest. `covers` accepted a path T's manifest names, or a known input
whose digest is still T's (ADR-082). A file added to the repository after T is in neither, so
every project whose K_P reads it was refused and ran whole.

But the restart's diff is a comparison of T's manifest with the working tree
(`SymbolFreeEdit.movedBesideSymbols` over `ReceiptInputTree.delta`). A path the working tree
names and T lacked is in its `Added` list: an added F# input is answered by the symbol diff,
and any other added path widens the run to every project. The refusal answered a path the diff
already answers.

Measured on the intelligence land host, 2026-11-25 to 12-01 (land daemon logs): 26 of the 30
adoptions that refused a project "outside the baseline manifest" cited only files tracked in
the repository, added after T; each refused 4 to 7 projects. The other 4 also cited a generated
bundle the working tree's manifest leaves out.

## Decision

`covers record current` also accepts a path the working tree `current` names (the tree the
restart diffs T to, `BoxBaseline.rebuild`'s `current`). A path neither manifest names, such as
a generated file or an unreadable directory, still refuses the project, as does a known input
whose digest moved.

## Rejected

- Recording added files as known inputs at T: T cannot know a file that did not exist yet.
- Refreshing T more often instead: impact-filtered lands earn no baseline, and the guard would
  still refuse every file added since the newest full pass.
