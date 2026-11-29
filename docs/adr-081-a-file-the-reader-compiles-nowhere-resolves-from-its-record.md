# ADR-081: a file the reader compiles nowhere resolves from its record

**Status:** accepted (2026-11-29). Narrows the "every analysable entry resolves" rule of the box
baseline (AUTOMATION-1793, `BaselineRebuild`) for one case.

## Context

A checkout with no full pass of its own restarts from the box's retained green baseline: it
rebuilds its impact index at a retained tree T from T's pinned analysis records, seals it at
T, and diffs T to its working tree. `BaselineRebuild.resolve` refused the whole tree when the
reading checkout's project model did not compile a file of T in the project T's record pinned
(`Miss.NoProject`). That covered two different cases with one rule:

- the file is compiled NOWHERE in the reader: it was deleted since T, or T is newer than the
  reader's branch point and added it;
- the file is compiled in ANOTHER project than the one T pinned: it moved.

On the intelligence land host, over the week to 2026-11-29, 34 box-baseline restarts logged
`tree T does not resolve: N analysable file(s) missed (no-project=1..9, no-record=0)`. Each one
then ran every configured project in full. A fresh workspace branched a little behind main is
the common case: T, the newest green main, holds files the workspace has not got yet.

## Decision

A file compiled nowhere in the reader resolves from the record T pinned, under T's project,
like any other row. The rebuilt index is then the one a daemon that had passed T holds: it
still has that file's rows, and its T to T' diff sees the file gone. A file compiled in another
project stays a `Miss.NoProject`: its project's key and judgement are no longer T's, so the
tree is still refused. A file compiled nowhere whose record is missing is still `Miss.NoRecord`.

## Limit, stated

The rebuild's soundness test (`SOUNDNESS: the rebuilt index selects for T to T' exactly what an
index built live at T selects`) covers the rebuild with every file present. For a deleted file,
the claim rests on the restart path treating a sealed row with no working file the way it
treats any deletion after a pass. That is the same path a daemon that passed T takes when
someone deletes the file, and it is not new here.
