# ADR-059: One outcome store; the verdict is a lookup; the daemon only accelerates

Status: Accepted (2026-10-29). AUTOMATION-1362 (epic). Supersedes, at the switch (§9), the
verdict-currency parts of ADR-018, 019, 021, 022, 023, 033 and 034, and makes the
correctness half of ADR-045 to 048 unnecessary. The maintainer's direction was to write this
and implement it without waiting for review ("we can change after the fact"), so the
judgement calls are recorded here (§12) rather than asked.

## Context

The convergence analysis (intelligence `results/handoffs/fshw-thrash-analysis-2026-10-29.md`,
§5 and §6) counted:

- 24 persisted stores that can affect correctness, plus 5 in-process memos;
- four different "are these the same inputs?" functions, each with its own walk and its own
  exclude handling:
  - `TreeHash` (the verdict);
  - `TestEvidenceKey` `K_P` (shared test evidence);
  - `ProjectModel.ProjectInputs` (whole-project evidence);
  - `TaskCache.merkleCacheKey` (plugin task results);
- a verdict that still *grades live daemon state*:
  - plugin statuses;
  - "settled";
  - receipts and Earned evidence held in memory;
  - generation-keyed fast paths.

Two defect classes dominate the six-week history, and both follow from that shape:

- **Chain C, "a key omits an input"** (16 tickets): 948, 1099, 1138, 1150, 1151, 1200,
  1217, 1247, 1003, 1255, 1256, 1273, 793, 1116, 1246, 824. Each new key re-derived its
  input set, so each could miss something.
- **Chain D, "no verdict, stale verdict, or false green from bookkeeping"** (25 tickets):
  800, 833, 838, 859, 873, 881, 887, 895, 897, 903, 941, 958, 962, 1040, 1104, 1107, 1110,
  1112, 1129, 1228, 1250, 1268, 1337, 1352, 1355.

AUTOMATION-681, 682 and 683 (46 slice commits, 19 ADRs, 3 reverts) exist mostly to make
the live state that a verdict reads race-free.

FCS checker state cannot be serialised, so the warm daemon stays. The question is only
whether **correctness** reads its memory. This ADR says it must not.

## Decision, in one paragraph

Every unit of verifiable work is an **action** with an **ActionKey**: a content digest of
its declared inputs, computed by one function over one walk. Every completed action
writes an immutable **outcome record** under its key to one **outcome store**. A verdict
for tree `T` is a **lookup**: compute the required actions for `T`, then look up a record
for each. It is green if all of them passed, red if any failed, and "no verdict" if any is
missing. `check` means "make the missing records exist, then look up". `confirm` means the
same with every test action required in full. `verdict` means look up without running
anything. The daemon fills the store faster, and that is all it does. Killing it, racing
it or restarting it can delay or omit a record. It can never make a stale record look
current, because a record is found only by the key of the inputs it was produced from.

## 1. One ActionKey

```
ActionKey(kind, inputs) =
  "ak1:" + lowerhex(sha256(utf8(
      "fshw-action-v1" LF kind LF
      for each (label, digest) in inputs, sorted by label (ordinal):
          len(label) ":" label "|" len(digest) ":" digest "|"
  )))
```

- **Inputs are labelled digests.** A miss names the label that moved, which today's
  `TestEvidenceKey.moved` and `KeyFingerprints` do in two different ways. A digest is a
  file's `ContentHash`, a nested ActionKey, or a tree digest. Nesting is how a key over many
  files stays a merkle key.
- **The encoding is length-prefixed,** as `merkleCacheKey` already is, so no label/value
  split can collide. Labels are unique: a duplicate label is a programming error and
  throws.
- **One walk, one exclude model.** Every file input of every action is a *projection* of a
  single walk: `TreeHash.files`, the verdict walk with `exclude` plus `verdictInputs`.
  `TestEvidenceKey.snapshot` already partitions that walk instead of walking again. Every
  other key does the same, so no second walker and no second exclude, gitignore or
  `SourceExcludedDirs` list can exist. Chain C's exclude members (1003, 1255, 1256, 1273,
  1274) are made impossible, not fixed one at a time.
- **One toolchain identity.** Today there are three: `TestEvidenceKey.toolchainOf`,
  `CheckCache.toolchainIdentity` and `TaskCache.scopeToToolchain`. The ActionKey takes
  one `toolchain` label from one function. That makes 1217 and 1247 moot.
- **No time in any key.** No mtime and no "racy window". Content only (ADR-008).

**Migration.** During shadow mode the four legacy functions keep their byte-exact recipes.
Changing them would invalidate every verdict and every evidence entry on every machine,
and it would confound the shadow comparison. At the switch, they are re-expressed as
ActionKey kinds (`tree`, `test`, `project-inputs`, `task`) in one release, with each
`Algorithm`/`Version` bumped once. That costs one cold cache per machine.

## 2. The outcome store

- **Location:** `~/.cache/fshw/outcomes/<repository namespace>/`. It is box-wide and
  shared by every checkout of one repository, exactly as the test-evidence store is
  (`TestEvidenceStore.directoryFor`). Keys are content addresses with repo-relative paths,
  so two checkouts holding the same bytes compute the same key, and a record earned in one
  speaks for the other. A built output embeds its checkout's path, so a check record names a
  referenced output by what a check reads of it, not by its bytes (§27).
  Every API takes its root explicitly. Tests use a temporary root
  and never the user's cache (the 1100 lesson).
- **Format:** one immutable JSON file per record, at
  `records/<key[4..5]>/<key>/<recordId>.json`. `recordId` is the sha256 of the payload, so
  re-recording an identical outcome is a no-op. The payload holds:
  - `schema: "fshw-outcome-v1"`, `key`, `kind` and `subject` (for example the project);
  - `inputs` (the labelled digests);
  - `outcome`: `pass` or `fail`, with counts where they apply;
  - `measurements` (duration);
  - `producer` (fshw binary identity, worktree, run id);
  - `recordedAt`.

  The file is an envelope `{checksum, payload}`, as in `TestEvidenceStore`.
- **Atomic write protocol:**
  1. Serialise.
  2. Write to `tmp/<guid>` in the same filesystem.
  3. Rename to the final path. Never overwrite: if the final path exists, it holds the
     same bytes by construction, so drop the temp file.

  A torn file, a bad checksum or an unknown schema is a **miss**. The file is moved to
  `quarantine/`. Nothing in the store can make a result green that a real run did not
  produce.
- **Reading:** `lookup key` returns the newest record for the key, ordered by
  `recordedAt` with ties going to `fail`. `history key` returns all of them; that is the
  flakiness input (§9 of the analysis). Several records per key is the point: a flake is
  two outcomes for one input set, and it is recorded rather than overwritten.
- **GC:** `gc now ttl maxBytes` deletes whole key directories whose newest record is
  older than `ttl` (default 14 days). It then evicts the oldest keys until the store is
  under `maxBytes` (default 256 MB). GC is opportunistic, run after a publication, and it
  never deletes a key the publication just looked up. A daemon runs it beside its test runs, so
  it also spares a key that gets a record while it works (FSHW-180). GC is correctness-neutral: it
  can turn a hit into a miss, and a miss means "run".

## 3. The lookup verdict

`LookupVerdict.decide required lookup` returns `Green`, `Red failing` or
`Missing missing`. These map onto the **existing** outcomes and exit codes: green is 0,
red is 1, and missing is the existing "no verdict" (3). **No verdict state, exit code or
ledger is added.**

The required set for command `c` on tree `T`, `R(c, T)`:

- **`plugin:<name>`**, one per configured non-test plugin (build, lint, analyzers, format,
  coverage, file commands). Its key covers the tree digest, the plugin name and the
  producer. Later, each plugin's own declared inputs replace the tree digest (§11).
- **`diagnostics`**: the FCS ledger, the `fcs` red-cause source that no plugin owns
  (ADR-024 case 3). Its key covers the tree digest and the producer.
- **`test:<project>`**, one per test project in the configured scope (`tests.projects`
  minus `tests.excluded`):
  - Under `confirm`, a passing record of scope **`full`** is required.
  - Under `check`, either a passing `full` record, **or** a passing `impact` record for
    this tree's selection **and** a passing `full` record for the project under some
    earlier key. The second is the baseline of ADR-021, read from the store instead of
    from `full-suite-baseline.json`.

**Restart.** The store is on disk, and records are found only by content keys. A new daemon
(or none at all: `fshw verdict`) answers exactly as the old one would have for the same
bytes. The daemon's memory can add records. It is never consulted.

**Selection** (which tests an `impact` record covers) is out of scope here. The shadow
takes today's selection from the run report. AUTOMATION-975/976 replace it with traces.

## 4. Ledgers #8–#14 and the test-prune task key

Each ledger is replaced by a *query* over the store. None of them survives as a file.

| # | Ledger | Becomes | Makes moot |
|---|---|---|---|
| 8 | `full-suite-baseline.json` | "is there a passing `full` record for project P" | 833, 1032, 895 |
| 9 | `pending-verification.json` | the required actions with no passing record at the current key | 800, 1040 |
| 10 | `outstanding-failures.json` | the newest record for the key is `fail`, so the result is red until a passing record exists at the current key | 801 (a flake rate is `history`) |
| 11 | `whole-project-evidence.json` | a passing `full` test record at `K_P`, the project's ActionKey | 1320's sidecar |
| 12 | `runtime-coverage-not-ingested.json` | coverage is the action `coverage:<project>`; no record means missing | 1352 |
| 13 | `runtime-coverage-obligations.json` | the same as 12 | 1352 |
| 14 | `owner-publication-pending` | nothing: a crash leaves records missing, and missing already means "run" | 1347 |

**The test-prune task key** (`TestPrunePlugin.cacheKeyFor`) does not pin the tree. It keys
on the in-memory changed-symbol set, the pending-queue hash and `sessionHasTestEvidence`,
and that is why it needs the fail-closed `sessionHasTestEvidence` guard.

- **Step one (shadow phase):** add the tree digest as a key input. Adding an input can only
  turn hits into misses, never the reverse, so it is safe on its own.
- **At the switch:** the whole-run test-prune cache is deleted. A `BuildCompleted` whose
  required test actions all have records is a no-op by lookup, which is what the cache
  approximated.

## 5. TestPrune schema bumps stop deleting state

The ledgers were pushed out of the TestPrune DB into sidecar JSON because a schema bump
**deletes the DB file** (`Database.openCheckedConnection`; `PendingVerification.fs`
says so). Two changes end that:

1. **Outcomes never live in the TestPrune DB.** The outcome store is fshw's own,
   independent file tree. No TestPrune schema can reach it.
2. **In TestPrune, a schema rebuild drops and recreates core tables only, in one
   transaction.** Plugin-owned tables, and anything core did not create, are kept. The
   file is no longer deleted. The symbol index is derived data and is still rebuilt
   (`WasRecreated` stays). What a bump can no longer do is destroy state that is not
   derivable from the sources.

This makes 951's class (a non-additive schema meeting an older consumer) a refusal rather
than a deletion. That half already exists as `SchemaNewerThanConsumerException`.

## 6. Dropping the mtime-keyed `typeProviderCache` (1200)

`FrameExclusions.typeProviderCache` keys on `(path, mtime)`, the last mtime key, against
ADR-008. It is re-keyed on `(path, ContentHash.ofFile path)`. The verdict is then a pure
function of the bytes. Hashing costs a read, but a provider DLL is read only when an
option names it, which is once per project-options evaluation.

## 7. Shadow mode

- **Where:** at every verdict publication (`check` and `confirm`, `IpcOutput`), and at
  every `fshw verdict` read.
- **What:**
  1. Project the run's results into outcome records, and write them.
  2. Compute `R(c, T)` from the configuration, not from the run.
  3. Look the required set up in the store.
  4. Compare the lookup's outcome with today's.
- **The log:** one line is appended to `.fshw/shadow/lookup-verdict.jsonl`:

  ```json
  {"schema":"fshw-shadow-v1","at":"…","command":"check|confirm|verdict",
   "tree":"sha256:…","producer":"…",
   "today":{"outcome":"green|red|incomplete|model-unavailable","class":"green|red|missing","exit":0},
   "lookup":{"outcome":"green|red|missing","missing":["test:…"],"failing":["plugin:lint"]},
   "agree":true,"direction":"agree|stricter|looser|red-vs-missing","recorded":7}
  ```

  This is a **diagnostic log, not a ledger.** Nothing reads it to make a decision. It
  exists only to measure the switch criterion, and deleting it changes no answer.
- **Agreement** compares outcome classes: green with green, red with red, and anything
  else with missing. A disagreement is never noise. Each one is either a false green in
  today's verdict, a lost record or a mis-derived `R(c, T)`. It gets a ticket before the
  count continues.
- **Kill switch:** `FSHW_OUTCOME_SHADOW=0`. Shadow work is wrapped so that a failure in it
  is logged and **never** changes today's exit code or `verdict.json`.

The first shadow keys test actions by **tree digest**, which gives parity with
`verdict.json`'s addressing and no reuse across trees. Re-keying them on `K_P`, written by
the daemon's test runner, is the step that turns the store into an accelerator (§11). The
switch criterion is measured on the K_P keys.

## 8. The switch criterion

Replaced by §35 (Change 2).

The switch needs **0 disagreements over 50 consecutive intelligence lands** (server side)
**or**, laptop side, all of the following:

- 0 disagreements over **50 consecutive shadow lines** with `command ≠ verdict`, across
  FsHotWatch's own `mise run ci` and intelligence `./build.fsx check` runs;
- at least **10 `confirm`** lines, at least **10 lines with `recorded: 0`** (a publication
  that ran nothing, such as the first after a daemon restart, and answered only from records
  already on file), and at least **5 `verdict` reads** on a tree
  whose last publication was a different command;
- every one of those `verdict` reads agreeing as well.

It is measured with `jq` over the logs:

```sh
jq -s '[.[] | select(.command != "verdict")] | .[-50:] | map(select(.agree | not)) | length' \
  .fshw/shadow/lookup-verdict.jsonl
```

A disagreement resets the count. There are no "expected" disagreement classes. If one
appears by design, then `R(c, T)` is wrong: fix it, and restart the count.

**Amendment (step 3, 2026-10-29): the direction of a disagreement.** Every line also
carries a `direction`:

- `agree`;
- `stricter`: today is green and the lookup is not;
- `looser`: the lookup is green and today is not;
- `red-vs-missing`.

`stricter` and `red-vs-missing` count against the criterion with no exception.

`looser` is the case the lookup exists for. A restarted daemon, or a check that ran
nothing, refuses (exit 3) a tree the store already holds a full green for. A `looser` line
counts as agreement only when a `confirm` line on the **same tree** is green with
`direction: agree`. Otherwise it counts as a disagreement:

```sh
jq -s '[.[] | select(.direction == "looser")] as $l
       | [.[] | select(.command == "confirm" and .direction == "agree"
                       and .lookup.outcome == "green") | .tree] as $ok
       | $l | map(select(.tree as $t | $ok | index($t) | not)) | length' \
  .fshw/shadow/lookup-verdict.jsonl
```

**Amendment (step 3): where the shadow store lives.** During shadow the store is
`.fshw/shadow/outcomes`, per checkout. Tree-keyed records gain nothing from sharing across
checkouts, and a box-wide store written by every test that publishes a verdict in a
temporary repository is how 1100 leaked 98k directories. The store moves box-wide (§2)
together with the K_P re-key (§11 step 7). The location is only the root the store is
opened with.

## 9. Deletion plan after the switch

These are deleted in this order. Each is its own commit, with `mise run ci` and GitHub CI
green:

1. The verdict reads the lookup, and the shadow log goes.
2. Ledgers #8–#14, with their load/save, recovery and tests.
3. Receipts and their grading: `EvidenceReceipt`, `receiptSpeaksFor`, Earned evidence,
   `CohortSeal`, settled-read grading (ADR-033, 034), and the receipt-refusal path in
   `IpcOutput.publishVerdictWithReason`.
4. The whole-run test-prune task cache (§4).
5. The four legacy key functions, re-expressed as ActionKey kinds (§1).
6. `TestEvidenceStore`, folded into the outcome store. It is already a content-addressed
   store of `test` records under `K_P`; it becomes those records.
7. Re-scope the live-state guards (ADR-045 to 048 epochs, incarnations and generation CAS)
   to throughput and memory. Delete those whose only purpose was verdict correctness.

## 10. Which tickets each part makes moot

- **§1 One ActionKey:** 1003, 1217, 1247, 1255, 1256, 1273, 1274, and the reason for 1138,
  1150 and 1151.
- **§2–3 Store and lookup verdict:** 838, 859, 873, 887, 897, 903, 1104, 1107, 1129, 1228,
  1268, 1337, 1355, and the correctness stake in 938 and 939's remaining phases and in
  1359 and 1360.
- **§4 Ledgers:** 800, 801, 833, 895, 1032, 1040, 1320 (sidecar), 1347, 1352.
- **§5 Schema:** 885, 905, 951, 1041, and 1151's cold re-index cost.
- **§6:** 1200.

## 11. Implementation order (each step lands green on its own)

1. This ADR.
2. `ActionKey`: the pure function, the labelled inputs and `moved`, with tests.
3. `OutcomeStore`: atomic immutable records, lookup, history, quarantine and GC, with
   tests on a temporary root.
4. `LookupVerdict`: `decide` and `R(c, T)`, as pure functions with tests.
5. Shadow: record at publication, compare, and append the log; also at `fshw verdict`.
   **This is shadow mode.**
6. The test-prune task key pins the tree (§4, step one), and `typeProviderCache` is
   re-keyed (§6).
7. Re-key `test` records on `K_P` from the daemon's test runner. Accumulate shadow data.
8. TestPrune: a rebuild that keeps non-core tables (§5).
9. The switch (§8), then the deletions (§9).

## 12. Judgement calls made without review

- **Box-wide store, not per-checkout:** the same choice as the evidence store, for
  cross-checkout reuse. A per-checkout store would be simpler, but it would make a fresh
  workspace cold. That is the 1320 and 1304 cost this work exists to remove.
- **Several records per key, and the newest wins:** this keeps flake history as data
  instead of overwriting it. Ordering by `recordedAt` is a tie-break between *outcomes*,
  not a freshness rule. No record expires by time except through GC.
- **The first shadow keys tests by tree digest:** this gives exact parity with
  `verdict.json` first, so early disagreements point at bookkeeping, not at key design.
- **The shadow log is not a ledger:** it is a diagnostic and write-only. Nothing reads it
  for a decision. "No new ledgers" is therefore kept.
- **No `tree` ActionKey replaces `TreeHash` during shadow:** that is deferred to the switch
  to avoid a fleet-wide cold cache in the middle of the comparison.

## 13. Triage of 2026-10-29: folded, obviated and blocked tickets

**Folded into this epic, each a parity case** (`tests/FsHotWatch.Tests/LookupParityCasesTests.fs`).
The ActionKey and the lookup must get each one right. Today's machinery got each one wrong,
so its disagreement on these is expected:

| Ticket | The case | How the lookup gets it right |
|---|---|---|
| 641 | A test-prune claim was replayed after a hashed input the tests read had changed | The test action's key folds every file it reads, so a moved file means no record answers |
| 698 | A `notInputs` file read by a file-command gate can never invalidate its claim | A plugin's key folds what *it* reads, independent of the verdict tree's exclusions |
| 699 | A green verdict whose own suites report a failure | A failed suite is a `fail` record, and any fail is red |
| 1027 | An analyzer pass whose examined plus replayed files do not cover the model | One `analyze` requirement per model file; one without a record is missing |
| 1242 | A configured test project outside the discovery roots is never keyed | Requirements come from the configuration, not the model, so it is required and missing |
| 109 | "A pure `decide`, with effects as data" | `LookupVerdict.decide` is a pure function of recorded outcomes, and any store instance over the same directory gives the same answer |

641 and 699 have a second half that the shadow cannot yet see. In both, a run graded at
another tree had its reports filed for this one. Run directories carry no tree identity,
so shadow v1, which records from the published verdict, inherits whatever today's
grading accepted. That half is closed by step 7: the test runner writes records at launch
under the K_P of the inputs it actually ran over. Its tests land with that step.

**Obviated and cancelled.** These are covered by the deletion plan (§9):

- **1104** (filter-class receipts that never republish) and **1129**: §9.3, receipts and
  their grading.
- **800** (`test-rerun` spending a verdict; pending verification): §9.2, ledger #9.
- **696** (test-prune's summary cannot tell "passed" from "ran nothing"): a `test` record
  carries counts, so a zero-test record is visible as one. The summary line is no longer
  an input to any verdict (§9.1).

**On the path:**

- **1355** (`confirm` returned a prior run's verdict for an identical tree). Under the
  lookup, the contract is explicit. `confirm` requires a `full` record for every test
  project at this tree's keys. A record earned by an earlier invocation over the same bytes
  satisfies it, by design, and the record names its producing `runId`. "Forces execution"
  is not a property any verdict can verify, so `confirm --fresh` remains the verb for a new
  run. Until the switch, 1355 is documented behaviour, pinned by a test.
- **1200** (the mtime-keyed `typeProviderCache`): §6, in step 6.

**Blocked by this epic.** There are 28 tickets, including 938, 939, 682's remaining
scheduler work, 914 and 1331. Their live-state machinery is **not extended**. Where they
guard verdict correctness they are moot at the switch (§9.7). Where they guard throughput
or memory, they are re-scoped against the lookup afterwards.

## 14. The check-result store is part of the one store (AUTOMATION-1361)

The 1361 spike (intelligence `results/handoffs/AUTOMATION-1361-spike-2026-10-29.md`) found:

- **Persisting FCS checker state is a NO-GO** without an FCS fork.
- **A persisted, content-addressed check-result store with early cutoff and lazy re-check is
  a GO.** Its prototype served every result after a clean restart in 0.23 s, against a
  301 s median cold scan. One test-file edit after a restart took 13.6 s. It had 0
  mismatches against a full re-check.

That store is **not a fourth store.** It is the `check(file)` action of this ADR, filed in the
same outcome store:

- **Its key is an ActionKey of kind `check`** over:
  - the file's content;
  - the **API signatures** of the earlier files in its project (`ApiSignature` /
    `makeApiCacheKey`, made repository-relative);
  - the project's options other than `-o:`;
  - the upstream projects' output stamps;
  - the toolchain.

  The API-signature cutoff is mandatory. A content-only key made one comment edit miss
  1,584 files, 121 s, which is barely better than cold.
- **Its record's outputs are what plugins need without FCS objects:**
  - the diagnostics;
  - `fcsCheckSignature`;
  - `usedSignaturesHash`;
  - the file's own API signature, which feeds the next file's key.

  The record format gains an optional `outputs` object for this. A `test` record has none.
- **Plugin task results converge on the same schema:** `lint`, `analyze`, `format` and
  `build` actions keyed by ActionKey. `TaskCache`/`FileTaskCache` become a read-through view
  over outcome records, then go (§9.5). TestPrune's `test-impact.db` stays a **derived index**:
  symbol to test, rebuildable, and never the sole copy of an outcome (§5). Its rows are the
  input to selection, not to the verdict.

**Phasing.** This is §11 step 7b, after the K_P re-key, because both need the box-wide
store:

1. Persist `check` records, serve the hits at boot, and lazily re-check the misses in
   dependency order.
2. Add a `Replayed` arm of `FileCheckResult`, built from a record with no FCS objects, for
   plugins to consume. A plugin-cache miss demands a real check of that file.
3. **Abandon criterion** (the spike's): a clean restart on intelligence over 5 s, or a
   replayed result that disagrees with a forced re-check in the nightly full suite. Either
   stops the work at phase 1.

The project-options cache (4–10 s per restart) is filed separately as a quick win. It is an
accelerator, and no verdict reads it. §18 records it.

**Amendment (2026-11-01): check records are on for intelligence at a 27 s restart.**

- **Decision.** The maintainer enabled check records (`"checkRecords": true`) for
  intelligence at a clean restart of about 27 s, against the 5 s abandon bar above.
- **Why the bar is read this way.** The abandon criterion tests whether check records
  themselves work, not whether the whole restart is fast. Measured on fshotwatch.cli
  0.14.0-alpha.133 over five restarts of an unchanged intelligence tree:
  - every restart with records on started **0 FCS checks**, replayed all 2674 records and
    demanded none;
  - the same tree with records off (`FSHW_CHECK_RECORDS=0`) scanned in 192.5 s;
  - the replayed diagnostics were identical to a forced re-check with records off:
    **0 disagreements**.
- **Where the remaining time goes.** It belongs to other plugins, not to check records.
  Those tickets now carry the 5 s target:
  - the fantomas preprocessor checks every file on each scan, about 10 s (AUTOMATION-1436);
  - the replay waits on per-file plugin caches and on test-prune's extension refresh,
    about 14.5 s (AUTOMATION-1437);
  - options records miss their key on the first plain start after a gate, about 10 s once
    (AUTOMATION-1438);
  - the dbtypes-sync preprocessor, about 2 s.
- **What still abandons check records.** Any disagreement between a replayed result and a
  forced re-check in the nightly full suite. The restart-time half of the criterion no
  longer applies to check records alone.

**Amendment (AUTOMATION-1442): the abandon criterion's detector.** Nothing ran the
replayed-vs-forced comparison above. The detector is `fshw-bench replay` followed by
`fshw-bench replay-gate`, which exits:

- `0` when concluded steps were compared and agree, and some replay answered checks from
  records;
- `1` on any diagnostic difference, or a clean tree published green by one run and red by the
  other;
- `3` when nothing was compared, or nothing was replayed.

The "nothing replayed" refusal comes from measurement. On 2026-11-03 three setups agreed
vacuously:

- a binary built from each tree replayed 0 of 704 checks from the step before;
- a pinned binary across two commits replayed 0 on a GitHub runner (179 on a laptop; explained
  in §27);
- a second checkout of the same tree replayed 153, because the `project-outputs` label differed
  for the rest. A referenced project's built output embeds its checkout's path, so two
  checkouts of the same bytes key most check records differently. That limits the box-wide
  reuse §2 intends. Recorded here; not changed by this amendment. §27 (AUTOMATION-1478) changes
  it: the same setup now replays 351.

Measured, one records-on check plus one forced check:

- **FsHotWatch:** about 9 min each on a laptop and 15 min on a GitHub runner, tests included.
- **intelligence:** a median of 18.4 min per commit and a maximum of 69 min (the AUTOMATION-1440
  replay, 51 forced steps), on two cold daemons of a box the land queue also uses.

**Decision.**

- **FsHotWatch, scheduled here.** `.github/workflows/nightly-replay.yml` runs every night at
  06:17 UTC, plus `workflow_dispatch`, and takes about 34 min.
  - It tests a restart, which is the case check records exist for. One fshw is built from
    main's tip. It checks the tip with records on, then again on a fresh daemon in the same
    checkout (answering from those records), then once more with records off. It gates on
    the last two and uploads the replay and its outcome records.
  - A pair of commits was rejected. A release bumps every project's version, so the
    nightly after each release would replay nothing.
  - A failed scheduled run notifies the repository owner.
  - It exercises check records on a real F# tree with analyzers, lint and in-repo rules,
    under the binary about to be released: a pre-release detector.
- **intelligence: proposed, not yet scheduled.** The criterion guards intelligence's
  `checkRecords: true`, so its detector must run on intelligence's tree. That belongs on
  thellma-and-louisa beside `nightly-unfiltered`, and it is routed to the maintainer rather
  than changed here.
  - Proposed: a LaunchAgent `com.thellma.intelligence.nightly-records-replay` at 03:30 local.
  - In a dedicated workspace it runs `fshw-bench replay --count 1 --from main@origin
    --no-forced --check-cmd "./build.fsx check"` (filing records), then the same with
    forced re-checks into a second out directory, then `replay-gate` on that directory.
  - A non-zero gate reports through `nightly-unfiltered`'s loud-failure path (PostHog Error
    Tracking, then Zulip).

  Until it runs, the abandon criterion on intelligence has only this FsHotWatch-side detector
  and the hand replays.

## 15. What a gate waits on, and the forced scan (AUTOMATION-1370)

1370's handoff (intelligence `results/handoffs/AUTOMATION-1370-2026-10-29.md`) raised three
points.

- **What the gate is waiting on is the lookup's own `Missing` list.** It is not a separate
  field, and it is not a rendering of plugin statuses. `decide` names every requirement with
  no deciding record, which is precisely what the gate waits on. The heartbeat prints that
  list. Which daemon work will *produce* a missing record (`formatTimeoutDetail`'s
  knowledge) is accelerator detail. It may annotate the line, but it is never what decides
  that the gate is done.
- **The forced scan is not waited for** (`forceScanAndWait`'s `WaitForScan(-1)` returns
  at once on a warm daemon). 1370 suggested keying the lookup on the forced scan's
  generation. **Judgement call: no.** A generation is live daemon state, and keying a verdict
  on it is the defect class this ADR removes.
  - Under the lookup, `check` computes `R(c, T)` from the bytes on disk and then waits
    until every requirement has a record. It does not wait for a scan to finish.
  - A scan that did not happen leaves records missing, and missing is never green. The
    wait is therefore correct whether or not the scan was waited on.
  - Until the switch, today's bug stays today's. A shadow `stricter` line is the detector
    for it.
- **A gate under load cannot converge,** because outstanding symbols keep queueing new test
  runs while one is in flight. Under the lookup, convergence is per tree. Once every key of
  `R(c, T)` has a record, the answer is final for `T`. A run queued for keys that already
  have records is redundant work, which the scheduler may drop. It cannot hold the verdict
  open.

## 16. Step 7a, and the analyzer cache's cross-workspace replay

**Step 7a (merged as the first half of step 7).** The test runner records every project it
launched in the box-wide outcome store (`OutcomeStore.openFor`, beside the evidence
store):

- The record's key is `TestEvidenceRun.testActionKey`: K_P's labels as `kp:<label>`, K_P
  itself, and `run-scope` (`full` or `impact`).
- K_P is taken at **launch** and must still hold at completion. A run whose inputs moved
  under it files nothing. That closes the half of 641 and 699 that shadow v1 cannot see,
  a run graded at another tree.
- Passes and fails are both recorded, a timeout as a fail. A run that verified nothing
  (deferred, errored, no match) files nothing.

Step 7b gives the shadow these keys: the test-scope reply carries each project's
completion-time K_P, and `test:<project>` gains the K_P record as an alternative.

**The analyzer cache's replay across workspaces is the box-wide reuse working as
intended** (checked 2026-10-29, after `pin130` replayed 2,611 files on its first gate and
`./build.fsx lint` agreed with 0 findings). The key, `AnalyzersPlugin` `analyzers-merkle-v7`
under `TaskCache.scopeToToolchain`, is content-addressed and workspace-free:

- the file, **repo-relative** (`CachePathIdentity.keyOf`);
- the source bytes;
- the analyzer config chain's content;
- the fail-on-severity threshold;
- `used-signatures`, the shape of what the file resolved upstream;
- `fcs-signature`;
- the .NET toolchain.

The analyzer set enters twice:

- by **repo-relative path** (`analyzer-paths`);
- by **identity** (`analyzer-inputs`, `AnalyzerIdentity`): for an in-repository analyzer,
  the PDB's document checksums, re-verified against the tree on disk, plus its references
  and project file; otherwise the DLL's byte digest.

A disagreement between that receipt and the tree is a refusal, never a fallback. Two
workspaces whose analyzer DLLs differ in any rule therefore compute different keys, and a
replay cannot hide a finding a different analyzer set would report.

The remaining trust boundary is the receipt itself: an analyzer built from sources the tree
still holds. That is the property ADR-011 states.

## 17. Amendment (AUTOMATION-1361 phase 1+2a): the `check` key is canonical

The phase 1 of §14 had no consumer on its own. A persisted record holds no FCS objects, so it
cannot be handed to anything that reads `FileCheckResult`, and every plugin and the cohort seal
read it. Phases 1 and 2 therefore ship as one deliverable, "1+2a", behind a flag that defaults
OFF. It has three steps, each merged on its own while the flag is off:

1. The `check` record, keyed canonically (this section; `CheckRecords`).
2. A `Replayed` arm of the check result, consumed by the FCS ledger, the seal, lint and
   analyzers. A plugin that finds no answer in its own cache demands a real check. A plugin
   that would read FCS objects from a `Replayed` result fails loudly; it never degrades.
3. TestPrune's per-file analysis, replayed from its task cache.

**The in-memory API key cannot be persisted as it is.** `UpstreamFingerprints.ForApi` names
each earlier file by whatever signatures were recorded *before* its table was built.
- A cold scan therefore keys every file by its content.
- A later generation keys the same bytes by signature (`SettleApiIndex` then re-keys).

Persisted under that key, a record would be filed under one key and looked up under another.

**The canonical key.** It is an ActionKey of kind `check` over these labelled inputs:
- `toolchain`;
- `options`, the relative options hash;
- `file`, repository-relative;
- `content`;
- `project-outputs`, the bytes of every referenced project's output. That is stricter than
  the in-memory per-entry guard (ADR-037).
- `upstream`, the chain of §14, with one difference: each earlier file is named by the API
  signature **in its own record, under its own canonical key**, or by its content where the
  store holds no record or the record declares no signature.

Records are filed only in compile order. `CheckPipeline.PersistCheckRecords` walks each
project after the projects it references, and each file after the files before it. So the
writer computes exactly the key a later reader will. A check is filed only while its inputs
still hold:
- its bytes;
- its content upstream, which is exact and history-free;
- its options;
- every project output it read.

Soundness is the in-memory API key's induction, made history-free.

**A miss is never wrong, only slow.** An earlier file with no record is named by its content,
so the files after it miss until it is re-checked and filed. That is the spike's "lazily, in
dependency order".

**What a record carries.** The outputs object (`fshw-check-outputs-v1`) holds:
- the diagnostics, with in-repository paths relative;
- `fcsCheckSignature`;
- `usedSignaturesHash`;
- the file's API signature.

The `options` kind is reserved beside `check` for AUTOMATION-1372 (§18).

**The merge bar for every step.** Tests show four things. A restart replays every filed
check, and the replay equals a forced re-check. An edited file misses. An API edit upstream
misses every later file, in its own project and downstream. A comment edit upstream is cut
off once the edited file is re-checked. A changed option, toolchain or referenced output
misses exactly the files it reaches. A check whose inputs moved before filing is not filed.

The abandon criterion of §14 stands: if a clean restart on intelligence takes over 5 s, or a
replay disagrees with a forced check, the flag stays off.

**Step 2 found that an API signature must not depend on enumeration order.** The
intelligence-scale measurement compared each filed record with a forced live check. 560 of
2,670 API signatures differed, with no source change. FCS enumerates an entity's members and
nested entities in an order that can differ between processes, and `ApiSignature` named them in
that order. A record filed by one daemon would therefore miss in the next one. `ApiSignature`
now sorts an entity's members and nested entities ordinally before naming them
(`ApiSignatureTests` "an entity's members are named in ordinal order"). After the fix, 0 of
2,670 replays disagreed with a forced check, and a clean restart took 2.2–2.7 s with 0 FCS
checks. The in-memory API key changes with it, which is harmless: it was never persisted.

**Step 3: the daemon end to end.** `CheckRecordsRestartTests` runs the real CLI daemon, with
build, lint, a real analyzer and TestPrune, over a fixture repository with check records on.
The first daemon checks, files its records and stops. A second daemon over the unchanged tree
reaches the same green with 4 checks replayed, 0 FCS checks started and 0 demanded. An API edit
made while no daemon ran re-checks the edited file and the files compiled after it, 3 of 4, and
replays the one before it. Each daemon logs this tally as it stops
(`check-records: this daemon: …`). The test found two demand sources, both now fixed:
- **TestPrune never cached a first analysis.** Its `FileChecked` key was refused until the index
  held the analysis, which refused the write as well as the read. A file analysed once had no
  entry, so a restart demanded it. The key no longer asks the index. The state refuses only the
  read (`IFileCacheReadGuard`, `IndexedAnalysis.Guard`). Writing an entry for an analysis that is
  never flushed is sound: its read still needs the index to hold exactly that analysis.
- **Lint and analyzers skip NuGet `_content` sources** without a terminal status, so they cache
  nothing for them. A replay of such a file was demanded only to be skipped. Their states are
  `ISkipsOutOfRepoFiles`, and the framework answers that replay as `Update` would.

A comment edit is not cut off within the scan that re-checks it. The files after it are keyed
by the edited file's content until its new record is filed, so they are re-checked as well.

**A file compiled into several projects is checked under one, and it must be the same one in
every daemon (AUTOMATION-1432).** On intelligence a clean restart still started 15 to 28 FCS
checks, all in files linked into more than one project with `<Compile Include="../…" Link=…>`
and in the files compiled after them. The record key was not at fault: it names the project
through `options` and `upstream`, and pending checks are held by (file, project). The scan
checks a linked file once, under the first project of its tier to reach it
(`Daemon.freshForTier`), and that order was the project graph's hash order, which .NET seeds
per process. Each restart could check the file under a different project, whose record did not
exist, and that miss renamed the file in the project's chain, so the files after it missed too.
Two restarts on the same tree checked `Jj.fs` under GateHook and then under Vcs. A tier is now
listed in ordinal path order (`ProjectGraph.GetParallelTiers`), and `CheckRecordsRestartTests`
covers a file linked into three projects of one tier. A record is still filed only under the
project that checked the file. The other projects name it by content, which is stable, and
checking it under each of them would only buy duplicate checks.

**The startup work before the check tier is not covered by §14's 5 s bar yet.** A restart's
scan runs the preprocessors, then waits for the build plugin to leave Running before any check
or replay, because the checks read the project outputs the build rewrites (ADR-037). A record's
key also hashes those outputs, so serving records before the build would key them on outputs
the build may still replace. It would need every replayed key re-validated after the build.
That changes when a scan's answers are taken, so it is a design change and is not made here. On
intelligence that window was 15 s (18:00:05 to 18:00:20). The logs do not show how it splits
between the `dbtypes-sync` preprocessor and the build, because a `spawn` line names only the
executable.

## 18. Amendment (AUTOMATION-1372): project options are records in the same store

§14 left the project-options cache as a quick win: MSBuild evaluation, through Ionide's
design-time build, costs every daemon restart 4–10 s, and the 1361 spike read the options back
from a JSON file in 0.03 s. §17 reserved the `options` kind beside `check` for it. It is an
accelerator. No verdict reads it, and a miss only costs the evaluation that runs today.

**A stale replay is far worse than a miss.** A wrong option set makes every check of every file
wrong in a way nothing downstream can see. So the key covers what the evaluation actually read,
and the filer refuses whenever it cannot be sure.

**Two kinds, one store** (`OptionsRecords`, `OptionsInputs`):
- **`options-inputs`**, keyed by the request: the checkout root, the project files asked for,
  the toolchain (fshw's, Ionide's and the running MSBuild's assembly identities), the SDK
  MSBuild runs from (its resolved path, which names its version and what `global.json`
  resolved to), and the global properties. Its record names what the last evaluation of that
  request read, and the `options` key it filed. It is only an index: a missing or wrong one is
  a miss.
- **`options`**, keyed by the request and the state, read from disk at lookup, of every input
  that evaluation read:
  - `read:<path>`, a file's bytes: the project files, every resolved import (SDK imports
    included), each project's `project.assets.json`, every compile item the design-time build
    generated under `obj/` (a replay does not regenerate one a clean removed), and every file
    MSBuild opened;
  - `probe:<path>`, a path's bytes, `directory` or `absent`: each path MSBuild asked about (an
    `Exists` condition, a missing import, `GetDirectoryNameOfFileAbove`), and the
    `Directory.Build.*`, `Directory.Packages.props` and `global.json` of every directory above
    each project;
  - `listing:<kind>:<depth>:<dir>/<pattern>`, the names in a directory listing MSBuild made: a
    wildcard import such as `obj/*.props`, and every directory an item glob walked, including
    the SDK's default `**/*.resx` (on for F# projects);
  - `env:<name>`, the value of every variable set whose name the evaluation's files mention as
    `$(Name)` or `GetEnvironmentVariable`, case-insensitively, and of every `DOTNET_*`,
    `MSBUILD*` and `NUGET_*` variable set.

  A record is replayed only when every one of those is byte-identical. A miss names the labels
  that moved.

**How the inputs are found.** After Ionide evaluates, each project is evaluated again,
evaluation only, with Ionide's own global properties (`ProjectLoader.getGlobalProps`), both
without and with its target framework, as Ionide does. The evaluation runs through an
`EvaluationContext` over a recording `MSBuildFileSystemBase`. That records every file-system
question the evaluation asks, so the key is not a guess at what MSBuild reads. MSBuild loads
import XML without asking the file system, so `Project.Imports` adds the imports. The design-time
build reads the assets file after evaluation, so that is added explicitly.

**When nothing is filed.**
- A project failed to load, or none loaded.
- An input's status-change time (`FileStamp`, which no copy can set back) is later than the
  evaluation's start, less the racy window. An absent path is judged by the nearest directory
  above it that exists, so a file read and then deleted during the evaluation is caught.
  Measured on the box: none of the checkout's ancestors (home included) changed in two minutes
  of normal work. A busy ancestor only costs misses.
- MSBuild listed a directory TREE (a recursive enumeration). None did on intelligence or
  FsHotWatch. A walk that follows what MSBuild's follows (hidden directories, directory
  symlinks) need not terminate, and one that does not (`SafeWalk`) would key a different
  listing, so such an evaluation is simply not filed.
- A load with custom properties or a binary log always evaluates.

**What the key does not cover (judgement calls).**
- **Files the design-time targets read after evaluation, other than the assets file.**
  `ResolveAssemblyReferences` reads the package and reference-pack DLLs the assets file and the
  SDK name. Both are immutable per version, and both versions are keyed. A target that reads a
  file the evaluation never names would be missed.
- **Property functions that call `System.IO` directly**, not through MSBuild's file system.
  The `Directory.Build.props` look-up is seen by the recorder in the tests (a test that drops
  the walk-up probes still misses on a new one), and the walk-up probes cover it a second time.
- **Directory listings are names, not contents.** That is what an item glob depends on. Matched
  files whose bytes matter (imports) are `read:` inputs too.
- **The checkout root is in the request key**, so options are never shared between checkouts.
  Every path in them belongs to one checkout, and sharing would mean betting that nothing else
  in an evaluation depends on where the checkout is. One evaluation per workspace is cheap next
  to that bet. *AUTOMATION-1602 (b) measures that bet before taking it:* behind
  `optionsRecordsPortable: "shadow"`, each filed evaluation is also filed with the root as the
  token `${repo}` under two new kinds whose keys name no root (`OptionsPortable`), and a later
  evaluation in another checkout logs to `shadow/options-portable.jsonl`, beside the store,
  whether that record's key matched and whether its options equal the evaluated ones, field by
  field. Nothing is served from it. Serving is a later release decision on that log, landed with
  the one re-key that drops `root` from this key.
- **`AllProperties` and `AllItems` are not filed.** They are the evaluation's full dumps, which
  fshw never reads, and they would make a record many times larger. A replay carries them empty.

**Verified on real trees** (the spike's method: idle-gated, a fresh process per run, three runs).
- **intelligence**, 25 projects, SDK 10.0.401:
  - MSBuild evaluation took 6.90–7.31 s, plus 1.12–1.20 s mapping;
  - a replay took 87.8–88.9 ms, plus 23 ms mapping, with 0 evaluations;
  - **about 8.1 s saved per restart**;
  - a replay equalled a fresh evaluation for 25 of 25 projects.
- **FsHotWatch**, 14 projects:
  - evaluation took 2.93–3.05 s, plus 0.53–0.60 s;
  - a replay took 45–46 ms, plus 11 ms;
  - **about 3.5 s saved**, 0 mismatches.

A miss costs the listing as well: about 2.0 s on intelligence (9.1 s against 7.1 s) and 1.0 s on
FsHotWatch. A restart over unchanged bytes is the common case, so the trade is taken.
Re-discoveries after a project edit pay the listing. Moving the listing off the discovery path,
after the options are registered, is the follow-up if that cost shows up.

**Flag: `optionsRecords`** (`FSHW_OPTIONS_RECORDS`), OFF by default. It is a sibling of
`checkRecords`, not the same flag:
- the two accelerators fail differently. A stale option set is wrong everywhere, and a stale
  check is wrong in one file;
- §14's abandon criterion stops check records, and must not take the options cache down with it,
  or the reverse;
- each can be measured on intelligence with the other off.

Both file into the same store and share its GC.

## 19. Amendment (AUTOMATION-1428): three shadow bookkeeping defects, none a false green

Intelligence's land workspaces logged 15 `stricter` lines on the server and 3 on the laptop
between 2026-10-30 and 2026-10-31, on fshw 0.14.0-alpha.130 to 132. Each was traced to the
store's records and the daemon log. Today's verdict was right every time. The shadow was
wrong, in three ways.

**A later run's pass did not supersede an earlier fail in the same check (6 lines).** A check
ran a project twice: run 1 failed a test, the outstanding-failure ledger re-selected it, and
run 2 passed it. Today graded run 2 green. The shadow filed every suite of every run at the
publication's one instant. `lookup` breaks a `recordedAt` tie toward `fail`, so the lookup was
red. In one laptop case, the fail and the pass were under different keys (an `impact` fail,
then a `full` pass), so no tie-break could have helped. The fix: a failed suite is not filed
when every failed test is **named** in its report and each one passed in a run the check
attributed later (`supersededFailures`). The order comes from `TestRunReport.CheckRuns`, which
the check keeps in completion order (`runOrder`). This mirrors §4's ledger #10: a failure
stands until a passing record exists. It does not loosen the lookup. A failure nobody can name
(a raw throw, a crashed host), a run of unknown position, or a later run that did not run the
test leaves the fail filed.

**The baseline was pinned to the producer (2 lines and 2 reads).** `test-baseline` keyed on
the fshw binary. The land workspace runs the binary each landing branch pins, which moved
between alpha.124 and alpha.132 in these two days. Each new binary started with no baseline,
while today's watermark (`full-suite-baseline.json`) does not depend on the binary. The tests
a baseline vouches for are built from the tree, and the binary does not change them. So the
key is now the project alone. The `impact` record beside it stays pinned to the tree and the
producer.

**A full-suite run whose publication did not conclude filed no baseline (6 lines).** On
2026-10-30 at 22:49, run 248f25ac earned today's watermark. Its publication was `incomplete`,
and the shadow files nothing for an unconcluded publication, so every check the next day had
nothing to be relative to. A baseline names no tree, so such a publication now files the
baselines of the full-suite run it was graded from, and still nothing about its tree.

**Not fixed, and why.** The four alpha.130 lines on 2026-10-30 rest on a watermark earned at
12:12 that day by an alpha.126 daemon, which predates shadow mode. That evidence was never in
the store, and no keying can find it. The class ends once every binary on a box files
records, and the fix above lets a baseline filed by one binary serve the next. One more class
is predicted, though not yet seen. Today's watermark accepts a red full suite ("accounted
for") and carries its reds as outstanding failures. The store requires a passing full record.
A project that was red in the watermark run, and later passed only in impact runs, is
therefore missing in the lookup while today is green. If it appears, it needs its own ticket.
The `fshw verdict` read also keeps no K_P keys (`OutcomeKeys` comes from the daemon, and a
read has none), so a check that a K_P record alone made green can read as missing.

## 20. Amendment (AUTOMATION-1436): the format preprocessor's outcomes are records

§17 noted that a restart's scan runs the preprocessors before any check or replay. On
intelligence the format preprocessor alone took 9.4 to 10.3 s of a clean restart (2,674 files
checked, 0 rewritten): its memo of "the pinned Fantomas left these bytes unchanged" lived only
in the process, so every new daemon handed the tool every file again.

**The memo is now a `format` record in this store.** The key is an ActionKey of kind `format`
over:
- `recipe`: `fshw-format-settled-v1`;
- `fantomas`: the version the tool manifest pins;
- `editorconfig`: a digest of every `.editorconfig` from the repository root down to the
  file's directory, labelled repository-relative (`CacheInputs.editorConfigInputs`);
- `file`: the file, repository-relative;
- `content`: the file's bytes.

A restart looks each file's key up and hands the tool only the misses. Every checkout of the
repository reads the same records, as for `check` records.

**What is filed.** A `pass` record, only when the tool ran over the file without rewriting it
or failing it, and the key computed after the run equals the key computed before it. A rewrite,
a parse error, a timeout, or a save or `.editorconfig` edit that landed while the tool ran files
nothing. A false hit is the one failure that matters here: the preprocessor is the format stage,
so a record that named unformatted bytes would let a gate pass a file that needs formatting.
`FormatRecordsTests` covers each of these. A mutant that drops both guards turns two of its
tests red; one that drops only the second (the key after the run) turns the
`.editorconfig`-saved-mid-run test red.

**Judgement calls.**
- **The path is in the key.** Identical bytes at another path are not shared. An
  `.editorconfig` section can match a file by name, and a `.fsi` parses differently from a
  `.fs`, so the bytes alone do not decide the tool's output.
- **`.fantomasignore` and `.gitignore` are not in the key.** They decide which files are handed
  over, not what the tool says about one. They are read on every pass, as before.
- **No config key, on by default.** Check and options records are off by default because a
  stale one is wrong in ways nothing downstream sees. A format record is narrower: it can only
  skip a run of a deterministic tool over bytes it has already left as they are.
  `FSHW_FORMAT_RECORDS=0` keeps the memo per process, for measuring.
- **Lookups run in parallel.** A restart reads one record per file.

**Measured** (a fresh process per run, the pinned Fantomas, load average 25 to 35):
- FsHotWatch, 650 files: 4.9 to 7.2 s before, 139 to 140 ms on a restart after.
- A copy of intelligence's sources, 2,529 formattable files (Fantomas 7.0.6): 9.6 to 14.8 s
  before, 325 to 327 ms on a restart after. The first run after the change costs what a run
  cost before (9.9 s), plus filing.

## 21. Amendment (AUTOMATION-1437): a replay goes at the store's pace, not the plugins'

With 0 FCS checks, a clean intelligence restart still spent about 14.5 s replaying 2,674
records. Two waits caused it, and neither was the store.

- **The live-results bound held replays.** Each replay took a place under ADR-054's bound, and
  a place is given back only once every subscribing plugin has committed the result. When
  test-prune spent 6 s refreshing its extensions after the build, the places filled and the
  replay crawled at about 13 files/s. The bound exists for results that carry FCS objects. A
  replayed result carries none, so it now takes no place (`LiveResults.Bound.HoldFor`). Every
  result is still dispatched to every plugin before `BatchChecked`, and the gate waits on what
  it waited on.
- **Each plugin's cache replay re-read the disk per file.** About 1.6 of 2.2 ms of an analyzers
  replay was hashing every analyzer DLL, once per file, in series on the plugin's loop. A key may
  now share such work across a **dispatch batch** (`PluginFramework.DispatchBatch`): the event
  the loop takes plus every message already waiting, all admitted before the batch began. A key
  that reused the work says so. A hit under it replays a result true of the inputs it names. A
  miss is keyed again outside the batch before the handler runs, so a result is only stored
  under a key that read the disk for its own event. §18's rule holds: neither change decides
  anything.

**Measured on this repository** (645 files, warm restarts, debug logs): with the analyzers
alone, the scan's replay fell from 1.33 s to 0.59 s and the analyzers drained in 0.6 s. With
test-prune also running one test project, the scan replayed in 1.5–1.7 s and every plugin had
folded every replay within 0.1 s of the last one.

**Not done here.** Test-prune folds its `BuildCompleted` before the replays queued behind it, so
on intelligence its own replays still begin after its 6 s extension refresh, though the scan no
longer waits for them. Moving that refresh off the fold, and test-prune's per-file replay cost
(about 1.8 ms here), are follow-ups.

## 22. Amendment (AUTOMATION-1438): one evaluation, both start modes

After a cold `./build.fsx check` on intelligence, the next plain `fshw start` logged "no
evaluation of this request is filed" and evaluated for 10.1 s. Two causes were measured. The
request key was never one of them: both start modes compute the same root, projects,
toolchain, SDK and global properties.

- **The cold evaluation was never filed.** In a checkout that was never built, Ionide's
  design-time build writes each project's generated compile items under `obj/` and creates
  `bin/` beside the project while the projects are being evaluated. Those are §18 inputs (the
  compile items, and the project directory an absent probe there is judged by), so the filer
  refused: "...Intelligence.Build.AssemblyInfo.fs changed while the projects were evaluated".
  Every AssemblyInfo in that workspace carried a change time inside the 9 s evaluation, in load
  order. `file` now names every input that moved. When all of them lie in the requested
  projects' own directories, the loader waits for the racy window to pass the moment the
  first load returned, after every write its design-time build made, and evaluates once more.
  The wait rounds up and reads the clock again: truncating a fractional millisecond started the
  second evaluation up to 1 ms inside the window on Linux CI, where it was refused for the first
  build's own write. Judging from the latest change among the first evaluation's inputs instead
  would miss a write only the second evaluation's inputs name. That design-time build finds its outputs written and writes
  nothing, as MSBuild's incremental targets do, so it is filed. A second move, or a move outside
  the projects, still files nothing. §18's rule is unchanged: what is filed came from an
  evaluation during which no input moved.
- **The two modes ran with different environments.** The detached launcher sets
  `DOTNET_INTERNAL_ThreadSuspendInjection=0` for the daemon it starts; a plain `fshw start` runs
  with the runtime default. Every `DOTNET_*` variable was keyed, so a gate-started daemon missed
  what a plain one filed ("inputs moved: env:DOTNET_INTERNAL_ThreadSuspendInjection"), and the
  reverse. `DOTNET_INTERNAL_*` knobs configure the CLR hosting MSBuild, never what it reads, so
  they are no longer keyed by prefix. One an evaluation's files name is keyed like any other.

**Measured on this repository** (30 projects, restored but never built, debug CLI):
- before: the cold start was refused, and the next start evaluated again (8.5 s);
- after: the cold start evaluated twice and filed (14.2 s, against 9.9 s). The next start,
  under the launcher's environment, replayed in 0.1 s, and a plain start after it replayed in
  0.1 s too.

The cost is one extra evaluation, about 4–6 s, paid once by the first daemon in a checkout that
was never built. Every later start in that checkout saves a full evaluation.

## 23. Amendment (AUTOMATION-1441): test-prune's share of a restart's replay

§21 left two costs in test-prune.

- **Its first extension refresh held the fold.** A new process owes every extension a refresh on
  its first flush, which is the `BuildCompleted` a scan dispatches before its checks. On
  intelligence that refresh took 6 s, and every replay queued behind the build waited for it. When
  the refresh is owed only because the process has not refreshed yet (nothing indexed, no failed
  extension), it now runs on its own task, over the index the fold's refresh would have read: no
  flush writes the index until its answer is taken. A `FileChecked` folds while it runs. Every other
  event, a flush, a selection that queries the index, and a `BuildCompleted` that may wait for the
  diff take its answer first. A run launched in the meantime takes the extensions' failures before
  it reads anything, off the fold. What test-prune selects is unchanged.
- **Its per-file replay.** Profiled on this repository (646 records, info logging, quiet restarts),
  test-prune's fold of a replay costs 0.35–0.54 ms, not the 1.8 ms first estimated (that figure
  summed every plugin). Recording the replay's outcome took 80–120 µs of it, nearly all building
  the file's suppression (its `#nowarn` lines and every compiler flag), which only decides whether
  an error blocks. It is now read only when a diagnostic is an error: 5–6 µs per file. What is left
  per file: about 150 µs of task-cache lookup and replay reporting (the framework's, shared by
  every plugin), about 75 µs of key (the source is hashed for the key and again for the key's miss
  fingerprint), about 25–70 µs reading the file's analysis identity from SQLite on a fresh
  connection, and about 25 µs hashing that identity.

Neither change decides anything (§18). Not measured on intelligence: that needs a release.

## 24. Amendment (AUTOMATION-1438, again): a write outside the projects at the first start

§22 did not hold on intelligence. At fshotwatch.cli 0.14.0-alpha.134, a cold `./build.fsx check`
in a fresh workspace still filed nothing ("not filed: ...Intelligence.Build.AssemblyInfo.fs
changed while the projects were evaluated", with no second evaluation), and the next plain
`fshw start` evaluated for 12.2 s. The request key was the same in both modes: the box-wide store
held no `options` or `options-inputs` record for that workspace from the gate's daemon at all.

**Measured cause.** A sampler polled the change time of every directory that judges an absent
input outside the projects (the ancestors' `Directory.Build.*`, `Directory.Packages.props` and
`global.json`, home and the SDK included) while the gate ran in a fresh workspace. In the window
the filing is judged from, exactly one changed: the checkout root, at 13:15:07.104, 0.26 s before
the evaluation started, when `coverage/` appeared in it. test-prune's registration creates
`<root>/<tests.coverageDir>/<project>/` for every test project as the first daemon registers its
plugins, while discovery is already starting. The root is the directory the absent root-level
`Directory.Packages.props` and `Directory.Build.targets` are judged by (§18), and it lies outside
every requested project, so §22's second evaluation never ran. A later daemon finds `coverage/`
there and creates nothing, which is why the next start filed and every start after it replayed.

**Change.** An input that is not there when the filing is judged moved only because the directory
above it did. It is now evaluated once more as a move inside the projects is: after the racy window
has passed the end of the first load, and only once. That second evaluation reads whatever is
there then and is judged by the same rule; a second move files nothing. A file that was read and
then removed during the first evaluation is therefore never filed with that evaluation: the
second one, which read it absent, is. A file outside the projects whose bytes changed is still not
evaluated again: that is an edit, and its own file event re-discovers. "not filed" names an input
outside the projects when one moved, and how many moved, so the next refusal of this kind names
its directory.

Not changed: an absent input is still judged by its directory, so an ancestor that keeps changing
(a busy home directory) still costs a miss, now after two evaluations instead of one.

## 25. Amendment (AUTOMATION-1444): a K_P full fail the check re-ran green

The AUTOMATION-1440 replay of 100 intelligence commits on fshotwatch.cli 0.14.0-alpha.133 logged
19 disagreements. 18 of them were `stricter` checks: today green, the lookup red, with one test
project failing. Step 34 (intelligence c76bd3aebef5) has the shape. Full-suite run 6ef651bd
failed exactly one named Build.Dev test. The graded impact run eb571426 completed later in the
same check, ran that test and passed it. The verdict read 2 s later on the same tree agreed green.

**Cause.** §19's `supersededFailures` governs only what the shadow files under tree keys. The
test runner files its own records under K_P (§16 step 7a): the full run's fail under
`run-scope: full`, and the later impact pass under `run-scope: impact`. Step 7b's alternative
for `test:<project>` is the K_P **full** key, whose newest record stayed the fail. `decide`
reddens a requirement on any failing key of any alternative, so the check was red. The read
saw green because it has no K_P keys (§19).

**Change.** The clearance is a record in the store, so the lookup can see it:

- A failed run whose report names every failure in its summary (no unnamed failed row, no
  `other` row) is filed with the names in its outputs (§14). A timeout names nothing.
- A later **passing** run at the same K_P that passed each named failure of the newest full fail
  files a clearance. The clearance is keyed on that fail's key and run
  (`TestFailureClearance.keyOf`). It must be filed strictly after the fail (a tie goes to the
  fail, as in §2) and by a different run.
- Under `check`, a full fail with its clearance reads as a pass. That is ledger #10 (§4): a
  failure stands until it has passed at the current key. It is the evidence today's check grades
  green on: the full suite ran at these inputs, and every test it failed has since passed at
  these inputs. `confirm` never reads clearances, because today's confirm grades the full-suite
  run itself.

It does not loosen the lookup. Each of these stays red: a failure nobody named, a later run that
failed again or did not pass every named failure, a pass filed before the fail, a newer fail at
the same key (the clearance names the older fail's run), and any `confirm`.

**The tree-keyed records across publications (AUTOMATION-1472).** When check N's graded full run
fails A.x on tree T (today red) and check N+1 on T re-runs A.x green (today green), the shadow's
tree `full` key kept N's fail, so N+1's lookup was red. `supersededFailures` sees only one
publication's runs. `ofVerdict` reads test names only for a project that failed in that verdict.
A re-run after a flake is the normal recovery path, so this would have appeared in real use. The
replay checks each tree once per mode and never exercised it.

The tree-keyed records now get the same clearance:

- A failed suite's test record carries the failures it names (`namedFailures`). The report must
  name every failure it counts and count nothing but passes, fails and skips. A project the
  verdict records as timed out in that run names none. A project re-run alone under starvation is
  judged by its re-run, whose report names its failures; until FSHW-156 it named none.
- When a passing suite's record is filed, each of this tree's test keys for its project
  (`full` and `impact`) whose newest record is a named fail is offered to `clearanceOf`.
  The suite's passed names are read from its report (`Suite.Report`) only then.
- The rules are §25's: a different run, filed strictly after the fail, and every named failure
  passed. A pass in the same publication is at the same instant, so it never clears. That case
  stays with `supersededFailures`.
- `check` reads the clearance and `confirm` does not, through the same `lookupIn` as the K_P
  store.

Stricter, deliberately: `namedFailures` also feeds `supersededFailures`. A timed-out suite, or one
with `other` rows, is no longer superseded within one publication either. That matches today's
outstanding-failure ledger, which files a timeout at project level so that a later class-filtered
green cannot clear it (`TestReports.failuresOf`).

**A fail that names no test (FSHW-156).** Its record says so (`{"failedTests":"unknown"}`), and a
complete green run of the project clears it. A fail at either tree key is red, so a complete green
filed at the other key left such a fail standing. Complete means the graded full-suite run or the
run today's watermark names, the two runs the publication knows to be unfiltered. A filtered green
never clears an unnamed fail, and a named failure must itself have passed even in a complete run.
Within one publication, `supersededFailures` follows the same rule. At K_P no clearance is needed:
a complete green is filed at the full key itself and is its newest record.

## 26. Amendment (AUTOMATION-1443): a read finds the K_P keys the check named

§19 predicted this case and the AUTOMATION-1440 replay showed it, at step 0 (intelligence
6552ffddc769, the workspace's first full suite). The check line agreed green with `recorded`
21. The `fshw verdict` read 3 s later on the same tree and binary was `stricter`. Today said
`applies:green`. The lookup was missing `test:Intelligence.Build.Dev.Tests` and
`test:Intelligence.Tests.Unit`. Only the test runner's K_P records answered for those two, and
a read has no daemon to name K_P keys (`OutcomeKeys` is empty).

**Decision: the read gains the keys. Nothing is exempted.** Each check publication files, per
project, a record naming the K_P key the daemon gave it (`test-outcome-key`, keyed on tree,
producer and project; the key is in its outputs). A read with no keys of its own recovers them
(`withRecordedOutcomeKeys`) and looks them up in the box-wide store, through the same
command-aware `lookupIn` as the check. Two alternatives were rejected:

- **Exempt reads from K_P-only projects.** A read would then say less than the check it reads
  back, and a `verdict` line could agree while the lookup lacked the evidence today's green
  rests on. §8 counts `verdict` reads precisely because a read is the restart case.
- **Recompute K_P in the read.** K_P needs the project model and its options hash. Those belong
  to a daemon, and a read is defined as having none ("no socket, no run").

**Why this is not looser.** The recovered key is addressed exactly as the verdict is: the tree
and the fshw binary. A read on another tree, or under another binary, finds no key and stays
missing. What a key finds is judged as the check judges it: a K_P fail is red, and a cleared fail
(§25) is a pass only for a `check` read, never for `confirm`. The read still files nothing. The
key records are not counted in `recorded`, so a publication that ran nothing still logs
`recorded: 0`.

**The watermark run that was not graded (AUTOMATION-1476).** At step 0 the tree-keyed path also
missed those projects. The check's own full-suite run 9089c471 earned today's watermark, but the
graded run was the impact run after it, and `recordsOf` filed baselines only from a graded
full-suite run. A publication now knows the run its green is relative to (`BaselineRunId`, the
verdict's `FullSuiteRun` baseline). When it holds that run's suites, each passing project files its
`test-baseline` from it, as a graded full run's does.

Only baselines are filed. That run's suites stay `impact` records of the tree, as before, with
their named failures (§25). A `full` record of the tree would satisfy `confirm`, and today's
`confirm` grades only the full suite it ran itself. A project the watermark run failed earns no
baseline. A watermark run the publication does not hold, or a verdict that names none (anything
but green), files nothing. A baseline still names no tree and no binary (§19), so another tree or
binary needs its own impact records, and `confirm` never reads one.

## 27. Amendment (AUTOMATION-1478): a referenced output is named by what a check reads

§14's AUTOMATION-1442 amendment recorded that a second checkout of the same tree replayed only
153 of 704 checks. The `project-outputs` label hashed each referenced project's built output
byte for byte, and an F# compiler output embeds its checkout's absolute path:

- the PDB path, in the debug directory;
- the source file of every range, in the F# signature and optimization data. Those resources
  are deflated, so every byte after the first path moves too;
- a module version id and PE timestamp derived from all of the above.

So two checkouts of the same sources never had the same bytes, and §2's box-wide reuse held
only within one checkout.

**Decision.** A check record names a referenced output by `OutputIdentity`, a hash of what a
dependent's check reads of it:

- the metadata tables, with the columns that are file positions zeroed (a method's or field's
  RVA, a resource's offset);
- the `#Strings`, `#Blob` and `#GUID` heaps, the module version id zeroed;
- every manifest resource by name. An F# resource is inflated where it is compressed, and each
  occurrence of the checkout root is replaced by a placeholder. The pickled length in front of
  it is re-stated as the length after the root, so a path behind a one-byte length in one
  checkout and a two-byte length in another reads alike.

The root is matched under every spelling a build can embed: as the daemon names it, and with
symbolic links resolved (`/var` is `/private/var` on macOS), the longer first. An in-repo `-r:`
assembly in `upstream` is named the same way. A file that is not a managed assembly, has moved
since its plain hash was taken, or has no root to be independent of keeps its plain content
hash.

**What it does not hash, and why that is not looser.** Method bodies, the `#US` heap that only
method bodies read, and the PE and debug headers. FCS types a dependent against metadata and the
F# signature data. It never reads a method body, so a body-only change cannot change a
dependent's diagnostics. The in-memory guard (`CachedCheck.ProjectOutputs`) still hashes the
whole file. A real change still moves the key: an entity, a source file, a method, the assembly's
name, a resource or a type abbreviation (signature data only, no IL). `OutputIdentityTests`,
`CheckRecordsTests` and the real-compiler `OutputIdentityBuildTests` pin each of these. The
format is versioned (`pe-v1`). Records filed under the old key miss once and are collected by GC.

**Measured** with `fshw-bench replay` on FsHotWatch 276ae958: records filed in one workspace,
then a fresh workspace of the same tree replayed against a forced re-check. Both gates said AGREE.

| binary | checks replayed in the second checkout |
|---|---|
| main (276ae958) | 153 of 704 |
| AUTOMATION-1478 | 351 of 704 |
| AUTOMATION-1478, -1480 and -1479 | 704 of 704 |

**AUTOMATION-1479: a reference a project does not compile against is not keyed.** After 1478
the 353 misses were all in `FsHotWatch.Tests` and `TestPrune.Trace.Tests`. Each lists an xUnit v3
test project (`Xunit4RunnerFixture`, `FxTests`) with `ReferenceOutputAssembly="false"`: a
build-order dependency, in `ReferencedProjects` but with no `-r:`. Those builds differ in every
checkout: xUnit names its generated entry-point module randomly once per `obj/`
(`Xunit.AutoGenerated._jWJcAJDyU`), and `[<Fact>]`'s `[<CallerFilePath>]` puts every test file's
absolute path in the `#Blob` heap. Two fixes were weighed:

- **Normalize them in `OutputIdentity`** (mask the module name, rewrite the paths in `#Blob`).
  Rejected. The paths sit behind blob lengths, so a root of another length moves every later blob
  offset, and only a per-column canonical hash of every metadata table would absorb that. The
  module name is visible to a dependent with InternalsVisibleTo. Both would trade soundness
  arguments for a case no check reads.
- **Key only the references a project compiles against.** Chosen. FCS types a project against a
  referenced project only through that project's `-r:`, so a reference without one is read by no
  check: `CheckRecordsTests` pins that B1 does not see A without the `-r:`, as the positive control
  for the exclusion. `walkProject` now keeps a `ReferencedProjects` entry only when its output is
  among the `-r:` options, for both `upstream` and `project-outputs`.

A project that does compile against an xUnit test project would still miss across checkouts, for
the two reasons above. No project here does. A miss is never wrong, only slow.

**AUTOMATION-1480: a commit id is not a key input.** The other anomaly from §14: one fshw across
2721c0648bd9 -> ca4c273eea4c replayed 0 on a GitHub runner and 179 on a laptop. A throwaway run
of that pair on a runner (41630045883) reproduced 0, and every subject filed at both steps
differed in `upstream` alone. On a git-visible checkout the SDK's SourceLink appends the commit id
to the informational version: the runner's generated `AssemblyInfo.fs` read
`AssemblyInformationalVersionAttribute("14.0.0+ca4c273e…")`. F# compiles that file first
(`CompileBefore`), so it led every file's chain, and the same text is in each output's `#Blob`
heap and F# signature data. The laptop's jj repository has no colocated git, so
`Directory.Build.props` turns SourceLink off.

**Decision.** The build metadata (`+…`) of the informational version is not a key input:

- a generated compile item is named in the chain by its content with that argument's `+…`
  removed (`OutputIdentity.generatedSource`);
- an output's identity zeroes the same bytes in its `#Blob` heap and F# resources. A commit id
  is the same length at every commit, so nothing moves.

**Why a check cannot observe it.** The generated file declares no symbol a later file can name,
and a string argument cannot change its own diagnostics. FCS imports from a referenced assembly
only the attributes it acts on (InternalsVisibleTo, AutoOpen, the F# data-version attributes),
and never the informational version. Reflection can read it, but only at run time, and check
records hold diagnostics, not runs. A type provider could read it at design time, and none here
does. The version before the `+`, and every other attribute, still counts: a bump still re-keys.
`OutputIdentityBuildTests` builds one library with two `SourceRevisionId`s and checks that both
the output and the generated file name alike.

Measured with the fixed fshw on a runner, on the same pair (41649087683): 0 -> 179 of 704, the
laptop's number. The 525 left are the projects the release bump reached and the projects that
reference them, whose versions really changed.

**AUTOMATION-1482: TestPrune's analysis is a record too.** In the 704-of-704 replay the second
checkout's daemon still started 704 FCS checks, all demanded by a plugin. A per-plugin tally
(`PluginHost.DemandTally`, now logged when a daemon stops) measured who demanded them:
`test-prune 704`, and no other plugin. Lint, analyzers and format-check answered from their
box-wide task caches (`CacheResidency`). TestPrune's `FileChecked` entry is workspace-local and
may be read only when the workspace's impact index already holds that analysis
(`IndexedAnalysis`). A fresh workspace's index holds none, so every replay was demanded. The
analysis reads the typed tree, which a replay does not carry.

Two answers were weighed:

- **Satisfy the demand from the check records.** Not possible as they stand. A check record
  holds diagnostics and signatures, not the symbols, edges and tests the index is built from.
  Adding them would put one plugin's index rows into every check record.
- **Give the analysis a record.** Chosen. The analysis is a function of the check it reads, so
  TestPrune files it (`AnalysisRecords`, kind `testprune-analysis`) when it analyses a live
  check. The key is the identity the index already trusts to skip re-analysis
  (`IndexedAnalysis.identity`: the source, the compiler signature, and the public shape of
  everything the check resolved outside the file), plus the file, its project and the analyser
  build. Paths are relative to the analysis root.
  - A plugin state can now answer a replayed check itself (`IReplayedCheckReader`). The
    framework asks before demanding a live check.
  - TestPrune answers when the record is filed, and folds the recorded analysis exactly as a
    live one: the index gets the same rows, and the changed-symbol diff and freshness gate run
    on the replayed diagnostics.
  - Any other replay is demanded as before.

The records are filed beside the repository's test evidence, whenever that store is wired. The
false-green guard is `TestPruneIndexReplayTests`. A fresh workspace (empty index, empty task
cache) answers every replayed check from the filed analyses, and its index then selects the test
that calls the edited value. With the records switched off the same test demands all three files
(RED).

Measured with `fshw-bench replay` on 276ae958, second checkout, fresh cache home:

| binary | replayed | FCS checks started | demanded, by plugin |
|---|---|---|---|
| AUTOMATION-1478 + 1480 + 1479 | 704 of 704 | 704 | test-prune 704 |
| + AUTOMATION-1482 | 704 of 704 | 0 | none |

The gate said AGREE.

## 28. Amendment (AUTOMATION-1502): a fresh, land-shaped intelligence workspace, measured

§27's second-checkout figures came from this repository's tree. AUTOMATION-1502 measured
the same sequence on intelligence (25 projects, 2731 checked files), with the fshw it pins
(0.14.0-alpha.137, which contains 1478, 1479, 1480 and 1482). Every run shared one fresh
cache home. Workspace A ran a cold `./build.fsx check`, filing records (2731 FCS checks,
1168 s). Workspace B was then created fresh on the same tree. Workspace C was also fresh,
with `FSHW_CHECK_RECORDS=0`.

| fresh workspace, same tree | records on (B) | records off (C) |
|---|---|---|
| checks replayed / total | 2731 / 2731 | 0 / 2731 |
| FCS checks started | 119 | 2731 |
| demanded, by plugin | test-prune 119 | none |
| FCS scan, build done to all checked | 3 s (+8 s demanded) | 375 s |
| wall time to verdict | 593 s | 767 s |
| test projects reused from evidence | first run 0 of 7 (0 lookups), second run 4 of 6 | first run 0 of 7 (0 lookups), second run 6 of 6 |
| bytes hashed for evidence keys, per test launch | 287 MB | 287 MB |

`replay-gate` on B (records-on run against a forced re-check): AGREE, 1117 diagnostics in
each, both green.

The 119 are the first check tier's files (8 projects). A analysed them but filed no
analysis record (AUTOMATION-1506). Most of the wall time is now the first test run: an
evidence-gap full suite that does not consult the evidence store (AUTOMATION-1508).

**One edit while the daemon is stopped** (a string literal in a function body, compile item
304 of 655 in the largest project):

| | records on (B) | records off (C) |
|---|---|---|
| FCS checks started | 1949 (782 replayed) | 2728 |
| the CheckRecordsRestartTests bound | 1949 | |
| new check records filed | 1 | |

The count holds the bound: the edited file, the 351 files after it and the 1597 files of
its dependents. But 1948 of those checks reproduced records already filed under their
post-edit keys, because no check waited for the edited file's API signature
(AUTOMATION-1507).

## 29. Amendment (AUTOMATION-1508): a fresh checkout's first run consults the evidence store

§28 measured where a fresh workspace's time goes once check records replay: its first test run.
That run is a full suite, because the checkout holds no full-suite baseline (ADR-021), and it made
no evidence-store lookup. Two rules made it so. A run owed a baseline consulted no evidence, and a
run that reused anything never earned a baseline. Each existed for the other: a checkout that
reused but could not earn a baseline would answer "no verdict" for as long as the evidence lasted.

**Decision.** A run owed a baseline looks every project up like any other run, and launches only
the projects that miss. A full-suite run earns the baseline when every project either ran or held
its reuse at completion. A held reuse is a K_P hit: a full-project green earned at byte-identical
inputs (tree, closure, toolchain, options, declared environment), re-keyed when the run completes.
Every one of its tests ran at exactly these inputs, so the watermark's claim (the tests a later
filtered run skips were last executed at the baseline) holds. This is §2's rule for every other
record: a record earned in one checkout speaks for another holding the same bytes.

It does not loosen anything else:

- `confirm`, an explicit full-suite scope and an unreadable verification ledger still make no
  lookups. Those owe a run of everything, or a full suite that passed here.
- A reuse whose key moved during the run is withdrawn and reports a deferral. That project is
  neither passed nor a recorded red, so the run earns no baseline, and the next run looks it up
  again.
- A project with an outstanding failure is never looked up.

`TestEvidenceRunTests` pins this. A fresh checkout of an earned tree launches nothing and earns
its baseline. A non-identical closure, a failing tree and a reuse withdrawn mid-run are the
guards; the last one earns no baseline. A fresh checkout under `confirm`, or with an unreadable
ledger, makes no lookup.

**Measured** with `fshw-bench replay` on FsHotWatch 0a3ab019, one fresh cache home per binary.
Workspace A ran a cold check, filing evidence; a fresh workspace B on the same tree then ran
records on, then forced:

| B's first check | main (0a3ab019) | AUTOMATION-1508 |
|---|---|---|
| evidence lookups | 0 | 3 |
| projects reused | 0 of 4 | 3 of 4 |
| test run | 499.5 s | 4.5 s |
| wall time to verdict | 531 s | 57 s |
| verdict, shadow lookup | green, agree | green, agree |

`replay-gate` said AGREE for both.

## 30. Amendment (AUTOMATION-1507): the early cutoff at a restart

§14 made the API-signature cutoff mandatory, and phase 1 said to "lazily re-check the misses in
dependency order". §28 measured that a restart did not: after one edit inside a function body, the
1949 files after the edited one, in its project and downstream, started their FCS checks at the same
moment as the edited file, and 1948 of them reproduced records already on file.

**Cause.** A scan dispatches every file of a project at once. Each file's record was looked up by a
walk of the store taken before the edited file had been checked. In that walk the edited file has
no record, so it is named by its content, and every file after it, and every project referencing
its project, is keyed differently from its record. Nothing looked again once the edited file's
check had declared its signature, because records are filed only when the scan ends.

**Decision.**

- A replay walk names a file the store has no record of by a check of this pipeline that is pending
  and still holds: exactly what `PersistCheckRecords` would file, under the same canonical key. So a
  file after it is keyed by the signature the edited file just declared. Projects downstream are
  checked after the projects they reference, so their walks see it at once.
- A scan declares the checks it dispatches (`ExpectChecks`). A file whose record misses waits for
  the first file before it in its project that has no record, when that file's check is dispatched,
  has not returned, and the file before it was answered from the store. Then it walks again.
- When the edited file declares the signature its record had, the files after it replay. When it
  declares another, the next miss follows a pending file, so nothing waits for it, and the files
  after an API change are checked at once, as without records. A miss at a project's first file
  waits for nothing, so a cold scan, with no record at all, costs what it did.

Waiting cannot deadlock a scan. The scan queues each project's files in compile order and takes
them first in, first out, so a file a check waits for was taken before it. `EndExpectedChecks`
releases any wait when the dispatch ends, however it ended.

What it does not change is what a replay may answer. A replayed result is still found only under
the key of the inputs it was produced from. A file with errors has no API signature, so it is named
by its content and nothing after it is cut off. `CheckRecordsTests` pins the cutoff in a project and
downstream, against a forced re-check, and the API edit and the file with errors as the positive
controls. `CheckRecordsRestartTests` pins it for a real daemon: a body-only edit while the daemon is
stopped starts 1 FCS check (3 before), while the API edit beside it still starts 3.

**Measured** with `fshw-bench replay` on FsHotWatch: main 0a3ab019, then a commit that edits one
function body in `StringHelpers.fs` (the API is unchanged). Each step ran records on, then forced;
one fresh cache home per binary.

| the edit step | main (0a3ab019) | AUTOMATION-1507 |
|---|---|---|
| checks replayed / FCS checks started | 229 / 504 | 732 / 1 |
| FCS scan, build done to all checked | 48 s | 3 s |
| new check records filed | 1 | 1 |
| verdict, shadow lookup | green, agree | green, agree |

`replay-gate` said AGREE on both steps for both binaries.

## 31. Amendment (AUTOMATION-1506): the byte budget holds what one large tree files

§28 traced the 119 files B demanded to TestPrune analysis records missing from the store. A filed
them, and GC evicted them. §2's GC evicts the keys with the oldest newest record once the store is
over `MaxBytes`, and the default was 256 MB. One intelligence tree files about 300 MB:

- TestPrune analyses are about 120 KB a file (symbols, dependency edges, tests). The largest
  is over 1 MB. There are 2731 of them, about 250 MB on disk;
- check, format and options records add the rest.

The evidence points to GC after A's test run (it runs at evidence filing and at the shadow's
publication). It evicted the oldest keys: options first, then the first check tier's analyses.
Those were filed at 16:45:53–57, and the first record that survived is stamped 16:46:16.
By the end of the measurement the store sat at 256 MB, every check record had been evicted by
the newer analyses, and no log said so, because both callers discard `Gc`'s result.

**Decision.**

- The default budget is 2 GiB, enough for six such trees. Workspaces of one repository at
  different trees share the store, and a land, a fresh agent workspace and the nightly replay
  each file a tree.
- `Gc` logs every eviction: how many keys, how many past the TTL and how many over the
  budget, the kinds, the bytes freed and the bytes left. An eviction is the one way a filed
  record becomes a miss, and it must not be silent.

**Rejected for now: compressing analysis outputs.** The JSON compresses about tenfold, but
compressing it changes the record format and every reader. The budget alone fixes the
measured miss. If a store at 2 GiB still evicts a tree's records in use, compressing the
outputs is the next step. A recency that counts reads, not only filings, is another.

## 32. Amendment (AUTOMATION-1583): GC reclaims from the kind over its share, superseded records first

§31 raised the budget to 2 GiB, "enough for six such trees". On 2026-11-11 intelligence's
store (on the always-on box) was over it again, and one GC evicted 13,504 check keys, 2,794
format keys and 1,383 analysis keys to free 286 MB. The store, read with jq:

| kind | records | keys | on disk |
|---|---|---|---|
| testprune-analysis | 18,087 | 1,335 | 2,125 MB |
| check | 7,065 | 7,065 | 15.5 MB |
| format | 2,781 | 2,781 | 3.1 MB |
| options, options-inputs | 2 | 2 | 3.5 MB |

§31's size estimate held: the newest analysis record of each key averages 122 KB on disk, so
one tree of 2,781 files is about 340 MB. Its capacity estimate did not. 16,752 of the 18,087
analysis records (92%, 1.96 GB) were **superseded**: older records of a key whose newest record
answers every lookup. The newest records of the 1,335 keys hold 162 MB. TestPrune files an
analysis after every live check, and each record carries its checkout and time, so the same
analysis filed by 26 checkouts (6,906 of the records repeat a checkout already filed) is a new
file each time. §2's "re-recording an identical outcome is a no-op" holds only when the bytes
are equal, and an analysis record's never are. The budget filled with copies, not with six
trees.

Then GC evicted by age alone. Check and format records are filed at a scan's start and the
analyses after them, so the oldest keys in the store were the small kinds, and check-record
replay (§17) lost its records to pay for duplicate analyses.

**Decision.** Over budget, GC reclaims only from the kinds over their fair share:

- **The share.** Each kind present may hold an equal split of the budget. A kind that holds
  less keeps all of it, and what it leaves unused is split among the larger kinds. Formally,
  the share is the largest `cap` with `sum over kinds of min(size, cap) <= MaxBytes`. On the
  store above, the small kinds hold 22 MB, so testprune-analysis's share is about 2.1 GB. It
  needs no kind table: a new kind gets a share the day it is filed. The test runner's `test`
  kind and options records are under it by orders of magnitude. A check record is about 2 KB
  and a tree about 6 MB. Even an equal split among six kinds (341 MB) holds about 57 trees.
- **Superseded records first.** In a kind over its share, GC deletes the superseded records
  first, oldest first, then whole keys, those with the oldest newest record first, until the
  kind fits. Deleting a superseded record never changes a lookup. It shortens the key's
  history, the flakiness input, and only in a kind over its share. On the store above this
  alone frees 1.96 GB without evicting any key.
- The TTL still evicts every kind. Kept keys are still never touched. When kept keys hold a
  kind above its share, GC evicts the oldest other keys until the total fits, as before.
- The log line says how many superseded records it deleted, of which kinds, and the share.

**Not chosen now, measured:**

- **Compression.** A gzip of a sample of 300 analysis records is 17 times smaller (33.9 MB
  to 2.0 MB). It would delay the problem, but it does not fix the eviction order: a kind
  that is 17 times smaller still evicts check records first when it fills the budget. It
  also changes the record format and every reader. It is still a valid next step if the
  answers alone outgrow the budget, which happens at about six trees of analyses.
- **Recency by reads.** It cannot be measured on this store: GC reads every record of every
  key on each run, so file access times show GC's reads, not lookups. With duplicates
  trimmed first and shares, no record in use was shown to be evicted for lack of read
  recency.
- **Not re-filing an analysis already filed.** This removes the duplicates at their source
  and is worth doing. It is a TestPrune plugin change. The budget rule above must hold
  whatever any one producer files.

## 33. Amendment (AUTOMATION-1568): what the shadow requires, and two misses that are not quarantine

**1. `ShadowVerdict.requirements` comes from the configuration.** §7 step 2 already says
`R(c, T)` is computed "from the configuration, not from the run", and the shadow did not do
that. It iterated the verdict's `plugins[]`, which leaves out a plugin that is idle with no
run record, so a configured gate that nobody ran on the tree was not required and the line
said `agree`. The required `plugin:<name>` set is now the plugins `.fshw.json` configures
(`DaemonConfig.requiredPluginNames`, pinned against what `registerPlugins` registers).

`plugin:test-prune` is required whenever `tests` is configured. That departs from §3's literal
"one per configured **non-test** plugin", and the departure is deliberate. Without it the
shadow read a real false green: a failing test-prune publication that carried no suites
answered green from the tree's earlier passing test records, because the `test:<project>`
requirements were all met and nothing required the plugin itself. The test plugin can fail
with no project carrying the failure; requiring it beside its projects is what keeps that
failure in the lookup.

**2. An unreadable outcome record is a miss.** `OutcomeStore`'s key reader (`readKeyFiles`,
which `readKeyWithOutputs` wraps) used to quarantine a record it could not READ and answer
the key from the remaining records. An
unreadable newest fail then returned the older pass, and permanently so once the file was
moved aside. Now an unreadable record makes the key a miss, and nothing is moved, as
`TestEvidenceStore.Lookup` already did. A record that reads back torn, mis-keyed or of an
unknown schema is still quarantined: those are positive evidence that the bytes are not a
record, where an unreadable file says nothing about what it held. GC (§32) finds no readable
record under such a key and evicts it as expired unless it is kept: a miss either way, never
an older answer.

**3. An unreadable `.fshw.json` is a line, not a silence.** A configuration the shadow cannot
read used to drop the shadow line. It now logs one with `direction: "not-compared"`, the
reason, and `agree: false`, so it breaks a §8 consecutive-agreement run the way §8's counter
reads it. Without `.fshw.json` there is no `R(c, T)`, so there is nothing to agree with, and
an agreement run that skipped such a tree would count a comparison that never happened.
`fshw analytics` reads the new direction.

**The recount.** Under this rule, 13 of the 31 server-arm lands previously counted toward §8's
50-consecutive-agreement criterion still agree (all on alpha.140). The 18 on alpha.136–139 read
`stricter`, because their trees have no `plugin:changelog-gate` record. Re-derived on AUTOMATION-1568;
the count for AUTOMATION-1536 is 13.

**Open blocker for reaching 50:** §3's remedy, per-plugin input keys in place of the tree digest. While
`plugin:<name>` is keyed by the whole tree, any tree without a record for a newly configured plugin reads
`stricter`, and the run cannot accumulate across such a change.

## 34. Amendment (AUTOMATION-1615): an evidence reuse consults the newest record at its K_P

§25 settled fail-then-pass: a full fail that a later run cleared reads green under `check`. This
is the other half, pass-then-fail, which the verdict lookup always kept red but which the
**reuse** path never consulted. `TestEvidenceRun.plan` answered a project from the test-evidence
store (`TestEvidenceStore.Lookup`), which holds greens only. A failing run files its record in
the outcome store under the same `testActionKey K_P "full"`, and deletes nothing from the
evidence store. The only guard was this checkout's `outstanding-failures.json`. So when checkout
A earned TX green at K_P and checkout B then failed TX on the same bytes (a flake outside every
closure, so K_P did not move), a fresh checkout C reused A's green: "reused: earned by run …"
over a key whose newest record (§2) was B's fail.

**Change.** Every reuse asks `TestEvidenceRun.reuseRefusal outcomes K_P earnedAt` before it
stands in for a run; `plan` turns a refused hit into a miss, logged with the run that filed the
fail. The reuse is refused when:

- the newest record at the **full** key is a fail, unless a §25 clearance of that fail's run is
  filed after it. A later full pass (fail-then-pass) is the newest record, so it reuses, as §25.
- an **impact**-scoped fail at the same K_P is filed at or after the full green that stands (the
  newest full pass, the clearance, or the entry's `earnedAt` when the full key holds nothing).
  See below.
- a file at either key, or at the clearance key, could not be **read**. The new
  `OutcomeStore.Store.TryHistory` returns `Error` for that where `History` and `Lookup` answer
  empty; an unreadable record may be the newest fail, so a reuse never reads it as "no fail"
  (§33's rule, applied to the one reader for which empty and unreadable mean opposite things).

A fail under a different K_P bears on nothing: it is a different key. With no outcome store wired
there is nothing to consult and the evidence store alone decides, as before; in the daemon the
store is always wired.

**The filtered scope.** An impact run of P at K_P ran a subset of the very tests the full green
ran, over the same bytes. A fail there contradicts that green exactly as a full fail does, so one
filed after it refuses the reuse. An impact fail filed before the full green does not bear: the
full run re-ran every test after it. A later impact pass does not clear it, because it may have run
other tests; only a later full green (or a §25 clearance of a newer full fail) does. That can cost a
checkout at that K_P a run it might have skipped, never a green it did not earn, and K_P moves on
any edit to the closure. Do not optimise this away: an impact-scope fail filed at or after the full
green blocks a full reuse, and only a later full green clears it, because it contradicts that green
on the same bytes; the cost of blocking is a run, never a false green.

**One function for every reuse.** AUTOMATION-1587's restart skip (`RecordedSkip`, not yet on
main) carried its own newer-fail check (`newerFails`, a full-key `Lookup`), which read an
unreadable record as no fail and did not see impact fails. It reads `plan.Reused`, which now has
every refused project removed with the reason in `plan.Misses`, so it needs no check of its own.

## 35. Amendment (AUTOMATION-1632): verify keys mechanically; the switch is an audit criterion; tests become records; key changes ship together

**Accepted** 2026-11-12: Changes 1–4 of AUTOMATION-1632, and from its Part 2 the type changes
T1–T3 and Shake's S1 (the key is the trace) and S2 (oracles). **Not accepted yet**, each needing
its own decision: S3–S5, R1–R3, N1–N7. This amendment is the first step of a re-architecture
accepted the same day as a rolling programme (below). The working plan, with its measurements,
is kept in the consuming repository.

**Why.** §14–§34 almost all patch a key that missed an input. A key built from *declared*
inputs drifts from the code that reads them. Two manual audits found 14 and then 6 false
greens, and nothing in this ADR's plan would have found the next one. Keys have to be checked
by a machine, and the switch has to wait on that check.

**Change 1: verify keys mechanically.**

- (a) A **clean-recompute audit** for every record kind: nightly, it recomputes a sample of
  records from scratch and compares them with what the store holds; `fshw audit` runs the same
  on demand (AUTOMATION-1633, extending 1442).
- (b) A **read-set audit** on Linux CI: an action that reads a file outside its declared inputs
  fails (AUTOMATION-1634).

**Change 2: the switch criterion. This REPLACES §8's.** Switch after **14 consecutive nights**
of the clean-recompute audit with **0 mismatches** over **≥ 200 sampled records per kind per
night** (every record, for a kind with fewer), **plus** the read-set audit green on FsHotWatch's
own CI. A mismatch resets the count. §8's shadow agreement stays, as a secondary signal only:
agreement with today's verdict is not correctness, because today's verdict is what had the
false greens.

**Change 3: tests become records.** A test class is an action keyed by the content digest of
what its recorded trace read, filed in the one store and verified Shake-style. Selection is the
set of test-class records that miss. AUTOMATION-975 is reframed to this; its recall and mutation
harness is kept as the shadow gate (recall 1.0 and a mutation miss-rate of 0, for 2 weeks). A
class whose trace is incomplete falls back to today's selection rule. AUTOMATION-1587 step 6 is
cancelled; the AUTOMATION-1450 shadow folds into 975.

**Change 4: key-schema changes ship together.** They ride the .NET 11 release (AUTOMATION-1622),
so consumers pay one cold scan: 1629, 1613, 1585 and 1602b. 1588's machine-independent keys get
their own later re-key, with the shared store. Hard cap: a key change not landed and gated within
three working days of the start of 1622's tool step ships without it.

**Types and traces.** T1–T3 and S1/S2 as written in AUTOMATION-1632 (AUTOMATION-1635, 1636), in a
new `FsHotWatch.Core` project that references no FCS. `FsHotWatch.Core` compiles with
`--reflectionfree`, which refuses `%A` and reflection-based printing at compile time; the trim/AOT
analyzers do not run for F# projects, so an AOT-publish smoke check is part of experiment E5.

**Order.** The audit (1a, then 1b) → T1–T3 with an S1/S2 pilot → .NET 11 with the batched
re-keys → the switch and §9's deletions → test-class records in shadow → the shared store →
setup steps (AUTOMATION-1630).

### The target

fshw becomes a small build engine: a demand-driven scheduler over verifying and constructive
traces in one content-addressed store. Every unit of work is an action, a pure function from the
inputs it needed to its outputs, run in a worker process that can be killed, sized, moved or
skipped because its record exists. A verdict is a lookup; nothing correct depends on a daemon
being alive. The property it is built and tested against: for every tree `T` and configuration
`c`, `lookupVerdict(store, T, c)` equals the verdict of a clean, from-scratch run of `T` under
`c`, under any interleaving of edits, concurrent engines, kills, crashes and restarts.

**Layers.** Dependencies point down only; L0–L2 reference no FCS, MSBuild or xUnit.

- **L0 types:** distinct digest newtypes, `RepoRelativePath` as the only path a key accepts,
  `ActionKey<'Kind>` / `Outcome<'Kind>` with the schema version in the type, `Purity`, `Verdict`.
- **L1 store:** immutable content-addressed blobs and immutable records (key → outcome, outputs,
  needs-trace); a record is valid iff every recorded need re-evaluates to the same digest; GC by
  roots, not per-kind byte budgets.
- **L2 engine:** `require(T, c)` → actions → look up and verify → schedule → record, with early
  cutoff on output digests and box-wide resource grants; single-threaded on a virtual clock so
  it can be simulated.
- **L3 workers:** processes speaking one framed protocol (compile, typed-unit, lint/format, test,
  traced setup commands, database templates); a crash or OOM costs one action.
- **L4 front ends:** `check`, `confirm`, `verdict` keep their meaning; new `audit`, `explain`
  and `gc`; the daemon is only engine + watcher + speculation + warm workers.
- **L5 distribution:** signed records, a shared store and remote execution of pure actions,
  last and behind 14 clean audit nights.

**A constraint the shape follows.** FCS's typed check results live only in the process that
produced them; FCS cannot persist or reload them. The only type information that survives a
process is what is compiled into a DLL or reference assembly. So the rehydratable unit is the
compiled project; a record holds only what was derived from typed results (diagnostics,
signature digests, analyzer findings, symbol digests), never the results; and any consumer that
needs a typed tree forces a fresh check of the files before it in that project. Checking,
analyzers and symbol digests therefore run as one composite action per unit in one FCS-holding
worker.

### Phases and their gates

- **Phase 0, accepted and in flight:** the audits (1633, 1634), the types (1635), the `Need`
  pilot (1636), and .NET 11 with the batched re-keys (Change 4). Its gates are this amendment's.
- **Phase 1, extract the core; the verdict becomes a lookup:** L0–L2 into `FsHotWatch.Core`
  under a deterministic simulation harness; the switch (Change 2) for check, analyze, lint,
  format and build only; §9 items 1–5. Gate: 14 clean audit nights; the simulation suite green
  with 0 violations of the property above; `fshw verdict` ≤ 150 ms and ≤ 120 MB.
- **Phase 2, workers and the broker:** test execution, lint/format, analyzers and build behind
  the worker protocol; one box-wide resource broker replaces the admission constants; idle exit;
  §9 item 7. Gate: no timing slower; ≥ 4 concurrent replay-dominated gates on one box with free
  memory ≥ 15%.
- **Phase 3, tests are records:** test-class actions in shadow (Change 3), then the selection
  machinery and §9 item 6 deleted. Gate: recall 1.0 and mutation miss-rate 0 for 2 weeks; median
  body edit runs no more than its covering classes (class grain; method grain is a later question).
- **Phase 4, constructive outputs:** traced setup, restore and build outputs in the store, so a
  fresh workspace materialises instead of building (AUTOMATION-1630). Gate: a fresh replayed gate
  ≤ 60 s; the hazard detector clean for 14 nights.
- **Phase 5, the unit of compilation:** run E2, then E1, E3 and E7 and act on them; splitting a
  large project is a first-class option. Its gates are those experiments' adoption criteria.
- **Phase 6, distribution:** signed records, the shared store, then remote execution. Gate: a
  tree checked on either machine replays on the other with 0 audit mismatches for 14 nights.
- **Phase 7, delete:** the plugin lifecycle, the remaining ledgers and memos, `CheckCache`,
  `FileTaskCache`, the impact database, the guard constants and every daemon-required path. A
  release note states what was removed and the line count.

**Acceptance: a rolling programme.** Phase 0 is accepted; Phases 1–7 are accepted as a rolling
programme. A phase starts only when the previous one met its written gate **and** showed a
measured benefit: a number against a target fixed before the phase starts (time, memory, tests
executed, concurrent agents, audit mismatches or lines deleted). Being cleaner alone does not count.
A missed gate stops the programme for a decision; a gate is never softened to pass. A change that
slows any timing is rejected and written up, not shipped behind a flag (AUTOMATION-1626).

### Experiments (criteria fixed before any data)

E2 runs before E1: E1's memory win needs the whole-tree FCS instance gone, and only E2 removes it.

- **E2:** can `typed-unit` run per project, with upstreams as DLL/reference-assembly references,
  and can the same process emit the DLL? Adopt if cold wall drops ≥ 20% with identical findings
  and symbol digests over 100 replayed commits, and (for the compile) outputs are byte-identical
  to MSBuild's.
- **E1:** is the persisted unit the project rather than the file? Adopt if box peak drops ≥ 4 GB
  on a cold gate and no timing is slower.
- **E3:** do reference assemblies cut off correctly on .NET 11? Adopt (delete our repair, enable
  `ProduceReferenceAssembly`) if AUTOMATION-1498's repro no longer reproduces.
- **E4:** idle exit versus resident, as AUTOMATION-1623 is written.
- **E5:** is the engine cheap enough in .NET? A pure-lookup `verdict` ≤ 150 ms and ≤ 120 MB
  (Native AOT first, with an AOT-publish smoke check of `FsHotWatch.Core`); otherwise revisit
  the engine's language.
- **E6:** database tests as pure actions via a template clone per class. Adopt if per-class
  overhead ≤ 150 ms with 0 result differences over 20 full runs.
- **E7:** do signature files cut off checking within a project? On a consumer repository's
  655-file project, adopt if a body-edit recheck or cold peak improves ≥ 20% with no timing slower
  and identical diagnostics, weighed against maintaining `.fsi` files by hand.

## 36. Amendment (AUTOMATION-1633): the clean-recompute audit compares stores by key

§35 Change 1a, first slice: check records.

**A record cannot be recomputed from its key alone.** A key is a digest; the tree it was
filed for is gone. So the recompute is per TREE, not per record: a check runs from scratch
under an empty cache home (`FSHW_CACHE_HOME`), so nothing replays and every check runs in FCS,
and it FILES what it computed into that home's store, the clean store. The audit then takes
every key both the clean store and the audited store (the box-wide one daemons serve from) hold,
and requires each stored record under it to equal the clean one. Equal keys, different outcomes:
a key that missed an input. That is `nix build --check` with the build replaced by a tree.

- **`RecordAudit`** (core) is the comparison; **`fshw audit`** and **`fshw-bench audit`** are its
  front ends. The bench carries it so a consumer pinning an older fshw runs it with the harness
  built from main. Exit 0 agree, 1 mismatch, 3 nothing compared (vacuous is never agreement),
  2 usage. Both stores are only READ (`OutcomeStore.readKeyAt`, `readAllWithOutputs`): the audit
  quarantines nothing in the store it judges.
- **What is compared** is per kind. A check record field by field: outcome, diagnostics as a
  multiset, FCS signature, used signatures, API signature, so a mismatch names what moved. Any
  other kind: outcome and the digest of its outputs (`AuditKind.generic`). The kind list is open
  (`--kind`); `check` is the default until another kind's comparison is shown not to red on a
  clean tree. A key's whole history is compared, not only its answer: a record a lookup once
  served is evidence too. An INDEX kind (`options-inputs`, `options-portable-inputs`), keyed by
  the request rather than by content, is the exception: its older records describe older trees,
  so only its answer is judged (AUTOMATION-1841), and it is filed as its key's only record.
- **Sampling** is seeded (`sha256(seed LF key)` order), so the same seed over the same stores
  audits the same keys and a red reproduces; the report lists the audited keys and `--key`
  re-audits any one. `--prefer-input <label>` samples a key shape first: AUTOMATION-1613's
  position-keyed records, when they land, are audited first by naming their new input.
- **Where it runs.** `fshw-bench replay --forced-clean-home <dir>` makes the forced re-check the
  clean recompute (records ON, empty home, emptied before each forced run, refusing a directory it
  did not make). FsHotWatch's `nightly-replay.yml` audits every shared key with the commit as the
  seed. intelligence's `nightly-records-replay` audits every shared check record a night (above §35
  Change 2's floor of 200) beside its replay gate, under fingerprints of its own.
- **The control.** `RecordAuditTests` plants a key that leaves a file's bytes out
  (`CheckRecords.Walk` over a hash that ignores that file), files a tree, edits the file, and
  recomputes into an empty store: the audit names exactly that file (outcome, diagnostics, FCS
  signature). The same history under the real key agrees, and two independent real FCS checkers
  filing one tree agree field by field (`CheckRecordsTests`), so the comparison does not red on
  a clean tree.

**What this slice does not see.** Only keys the night's tree reproduces are sampled: a record
filed for a tree no recompute visits is never compared. A wrong key that also changes the clean
run's key in step (both runs read the same undeclared input) agrees; that is the read-set
audit's job (Change 1b, AUTOMATION-1634). Kinds other than `check` (options, analyzer, format,
test-prune analysis, test evidence) are auditable with the generic comparison but are not yet in
the nightly: test evidence is not deterministic, and each kind joins once a clean tree shows it 0
mismatches.

**First audit, intelligence, 2026-11-13** (main `4f7bf60a`, fshotwatch.cli 0.14.0-alpha.146, the
box-wide store against one from-scratch check of that tree, about 20 min including the analyzer
build): `check`: 2842 clean keys, 1252 shared, **5 mismatched**, in 7 s. One record served
`Program.fs` two FS3536 errors under a key a clean check types green; four differ only in their
API signature, which feeds the next file's key. A 200-key sample with the commit as seed missed
all five, so intelligence audits every shared key. Other kinds through the generic comparison:
`format` 2782 of 2782 agree; `testprune-analysis` 1451 of 2842 differ because its outputs carry
the producing checkout's absolute paths (a comparison to write, or a defect, before it joins);
`options-inputs` 1 of 1 differs in its directory listing. None of these kinds is in the nightly
yet.

**Second slice (AUTOMATION-1633): a comparison per kind.** The generic comparison flagged
differences no recompute can remove, so each kind now compares what its action computed and
nothing else.

- **Every kind** compares its outputs with each producer's checkout root replaced by a token at a
  whole path prefix (`PathToken.tokenize`, AUTOMATION-1602 (b)'s helper, which AUTOMATION-1664's
  API-signature normalisation is to reuse too). A record filed in another checkout names
  its files under that checkout's root; a sibling such as `<root>-old` is still a different file.
- **`options-inputs`** compares `reads`, `probes`, `listings` and `envNames` as sets (`envNames`
  case-insensitively): they are collected concurrently and written in hash order, so two evaluations
  of one project file them in different orders. The one mismatch of the first audit was only that.
  Every other field is compared exactly.
- **`test`** compares the outcome and the counts, never the duration.
- **`test-evidence`**, read from the evidence store beside the outcome store (`--clean-home` names
  both), compares the project, the counts, and each test's name and status from the CTRF report.
  Not deterministic, so not compared: the producer (checkout, run id, tree hash, time), the
  duration, the report's id, timestamps and per-test durations, and the coverage report (its path
  names the run; its hit counts follow scheduling).
- Each comparator has a control: a planted real difference is flagged, a path-only difference (or
  an order, case or duration difference where the kind allows it) is not.

Measured 2026-11-13 on intelligence, every kind, the box-wide store only read: against the
nightly-replay checkout's clean store (main `4f7bf60a`) `format` 2782/2782, `testprune-analysis`
2842/2842 (1451 had differed by path alone), `options` 1/1 and `options-inputs` 1/1 agree; `check`
4 mismatched of 1251, the API signatures AUTOMATION-1664 tracks. Against an isolated checkout's
clean store (main `96fa3b4b`): `check` 3 of 1086 (the same three), `format` 2777/2777,
`testprune-analysis` 2774/2774. `options` and `options-inputs` keys name the checkout's absolute
paths, so only a recompute in the SAME checkout shares them (the nightly's does); `test` and
`test-evidence` shared no key in either run, because no other checkout had earned evidence for
those trees. They need a night whose warm pass files it before they can count.

## 37. Amendment (AUTOMATION-1585): an analysis is an `analyze` record, many keys per file

§16 put the analyzers' task-cache entries in the box-wide store every checkout shares, but a
task cache keeps ONE entry per file: a write deletes every sibling the writer knows of (from
its start's directory listing and its own last write). Daemons at two different trees
therefore evicted each other's analyses. A daemon at T2 deleted T1's entry for every file the
trees differ in; the next start at T1 found nothing for those files, demanded a live check of
each (§17) and analysed it again, deleting T2's. Each start at the other tree paid D, the number
of files whose key differs, on every alternation. The always-on box showed the slot holding one
version per file for all 2,785 files.

**Change.** Each analysis is also filed in the outcome store, as an `analyze` record
(`FsHotWatch.Analyzers.AnalyzeRecords`):

- **Key.** The task-cache key's terms as labels (`analyzer-paths`, `analyzer-inputs`,
  `fail-on-severity`, `analyzer-config`, `file`, `source` as a digest, `used-signatures`,
  `fcs-signature`), plus what a replay must also match to be exactly the analysis its key
  names: `checker` (FCS and FSharp.Core named exactly, `CheckCache.CheckerBuild.keyIdentity`),
  `options` (the project options relative to the repository: defines, language version and
  warnings change what an analyzer reads without moving the source), `analyzer-sdk` (the SDK
  release fshw hosts analyzers with), `toolchain`, and `recipe`, the hand-bumped
  `AnalyzeRecordSchema`. No fshw assembly identity (AUTOMATION-1616): a golden key test fails
  with "bump the schema constant, then update the golden".
- **Outputs.** The entries the analysis left in the ledger, after promotion, with paths under
  the filing checkout named relatively. A finding at Error severity files a fail, so a cached
  red is never read as a pass. A run in which an analyzer crashed, or that timed out, files
  nothing: it says nothing about the file.
- **Filing (AUTOMATION-1609's rule).** A completed live analysis files only when the store
  holds no readable record under its key (no AUTOMATION-1596 duplicates). The task cache may
  answer a file only once the store holds its record (a key-only probe); until then the file is
  analysed again and filed, so a workspace answered by its own cache still leaves the records.
- **GC.** No new rule: §32's fair share gives the kind its share. One tree is about 4 KB a file,
  11 MB for intelligence.

**Flag `analyzerRecords`** (`FSHW_ANALYZER_RECORDS`): `off`, `shadow` or `on`; **default
`shadow`**. `shadow` files and guards as above but never lets a record answer: where one would
have, the live analysis runs and is compared with it field by field, a disagreement logged at
warning with the field that differs, an agreement at debug. `on` lets a record answer in place
of a live analysis, a replayed check included (`IReplayedCheckReader`), so no live check is
demanded. Shadow is the default because the shadow period's evidence exists only where records
are filed and compared, and a shadow never changes an answer. Its cost: the first start of each
workspace re-analyses, once, every file its task cache answered before the store held the
record. Switch to `on` once the shadow has run on real trees without a disagreement. (The
default became `on` in §39.)

**Acceptance (E3, `AnalyzeRecordsTests`).** Daemons start alternately at T1 and T2 (differing in
two files, one finding fixed) over one box: with records `on`, after each tree has run once, a
further start at either tree analyses nothing and demands nothing, and a fresh workspace at an
analysed tree analyses nothing. With records `off`, the same alternation re-analyses and demands
both differing files on every start (the control).

**Not changed.** The task cache is still written and read (under the guard above); retiring the
analyzers' task-cache entries, and doing the same for `lint`, is follow-up work once the shadow
has run.

## 38. Amendment (AUTOMATION-1636): the key is the trace — the `Need` pilot, in shadow

§35's S1 and S2, piloted on one action kind: the analyzer action. Shadow only; the Need key decides
nothing.

**S1, in `FsHotWatch.Core` (`Need.fs`).** An action is an `action { … }` computation, an
`Action<'T>` whose constructor is private. It reads its inputs only through `Need.*`:

- `Need.file : RepoRelativePath -> Action<byte[] option>` records the content digest. An absent
  file is recorded as absent, and absence is an input too.
- `Need.upstream : OutputLabel -> Action<OutputDigest>` reads an output another action produced.
  An output nobody produced stops the action (`NeedError.NotProduced`).
- `Need.oracle : Oracle<'Answer> -> Action<'Answer>` and `Need.env : EnvVarName -> Action<string option>`.

The world (`World`: files, upstream outputs, oracles) goes to `Action.run`, never to the action,
so an action has no API to read an undeclared input. Each `Need` returns the value and records
one `Needed` per subject. A subject answered twice with different digests is refused
(`NeedError.Inconsistent`), because no single key could describe that read. `NeedTrace.key<'Kind>`
makes the trace an `ActionKey<'Kind>`. `KeyInput` gains `Absent`, `Upstream` and `Oracle`, whose
subjects are `absent:`, `upstream:` and `oracle:`. Every existing subject is unchanged, so no key
moves. `NeedTrace.diff` names each need added, removed or changed.

**S2, oracles.** A closed `OracleQuestion` with one typed `Oracle<'Answer>` per case:
`dotnetSdk : Oracle<string>` (the SDK a `dotnet` resolves here, `DotnetToolchain.identity`),
`variable name : Oracle<string option>` (unset differs from empty), `toolManifest :
Oracle<byte[] option>` (`.config/dotnet-tools.json`) and `platform : Oracle<string>` (the .NET
runtime identifier). They are asked again on every run, and only the answer's digest
(`AnswerDigest`) enters a key. In the plugin, the SDK and the manifest are asked once per
dispatch batch, because they read files; the variables and the platform are asked at every
analysis.

**The pilot (`FsHotWatch.Analyzers.AnalyzeNeeds`).** The analyzer action needs:

- its file (the source text the check analysed);
- the upstream outputs `check/fcs-signature`, `check/used-signatures`, `project/options`,
  `analyzers/paths`, `analyzers/inputs`, `analyzers/config`, `analyzers/fail-on-severity`,
  `host/checker` and `host/analyzer-sdk`;
- the oracles: the SDK, `DOTNET_ROOT`, `NUGET_PACKAGES`, the tool manifest and the platform.

For every keyed analysis, the plugin computes today's task key and this trace. It compares both
with the same file's previous analysis in this process. Two correct keys move together, so a
disagreement is one key moving while the other held. It is logged at warning, tag `analyzers`,
with a fixed and greppable form:

    need-shadow disagree file=<repo-relative path> today=held need=moved inputs=<subject>,…
    need-shadow disagree file=<repo-relative path> today=moved need=held inputs=<term>,…
    need-shadow error file=<repo-relative path> reason=<why the action produced no trace>

`today=held need=moved` means today's key missed the named inputs, which makes it a false-replay
candidate. `today=moved need=held` means the action does not declare the named terms of today's
key. Agreements are not logged. The key the plugin answers with is today's, whatever the shadow
says.

**What it already shows.** Today's task key omits the project options. `AnalyzeRecords` names them,
but the task key does not. It also omits every oracle except what the checker build implies. So an
options-only edit, for example a define, holds today's key and moves the Need key:
`… today=held need=moved inputs=upstream:project/options`. That is the positive control in
`AnalyzeNeedsTests`. A tool-manifest edit is the same case: `inputs=oracle:tool-manifest`.
Variables and the platform are fixed for a process's life, so within one daemon they cannot
disagree. The comparison is per process, and a cross-process comparison needs the trace filed (S3
and later).

**Packaging.** `FsHotWatch.Core` is not a package of its own (AUTOMATION-1668: one library,
with a CLI). `FsHotWatch.Analyzers` references it with `PrivateAssets="all"` and carries
`FsHotWatch.Core.dll` in its own nupkg's `lib/`, so the nupkg depends on no `FsHotWatch.Core` package.

## 39. Amendment (AUTOMATION-1585): `analyzerRecords` defaults to `on`

§37 shipped `analyzerRecords` with the default `shadow` and said to switch to `on` once the
shadow had run on real trees without a disagreement. It has, so the default is now `on`
(`AnalyzeRecords.RecordMode.Default`). `shadow` and `off` are unchanged and still selectable,
through `.fshw.json` and through `FSHW_ANALYZER_RECORDS`.

**Flip criterion.** §37 wrote none beyond "without a disagreement", so it is recorded here: the
shadow agrees completely on every measurement taken, and reverting is cheap (one config value,
no data migration, no key change). Both hold:

- **Agreement.** The nightly replay audits agreed on `analyze` 778/778 and 784/784.
- **A real tree.** Intelligence tree 0d6bd981, fresh workspaces, fshw built from `main`:

  - B2, default `shadow`: 2,786 live analyzer checks; idle live heap 7.72 GB, footprint 9.7 GB.
  - B3, `"analyzerRecords": "on"`: 0 live analyzer checks, 0 demanded; idle live heap
    0.36 GB after GC, footprint 1.9–3.3 GB; gate green; 0 shadow/on disagreements.
- **Revert.** `"analyzerRecords": "shadow"` in `.fshw.json`, or `FSHW_ANALYZER_RECORDS=shadow`,
  puts any consumer back on the old behaviour without a release.

**After the flip.** The nightly `analyze` audit keeps running. Any mismatch reverts the default to
`shadow` and reopens AUTOMATION-1585.

## 40. Amendment (AUTOMATION-1765): GC files a tombstone of each key it evicts, and a miss says whether it was one

§31 made every eviction logged, but only as counts per kind. A lookup that found nothing filed
could not tell a key GC had evicted from one never filed. On the server (2026-11-17) every key
evicted at the 2 GiB cap since §32 was a testprune-analysis key: 10,748 in 19 GCs across both
stores. How many of them were looked up again, the number that decides the cap and the eviction
order, could not be counted. The analysis lookup returns an option and logs nothing. Check
records already classify their misses (`CheckRecords.RecordMiss.NotHeld`, 0 in 191,343), but no
other kind does.

**Decision.**

- **Tombstones.** Each GC that evicts keys writes one file,
  `evicted/<UTC ticks, 19 digits>-<nonce>.tsv`, under the store root (`EvictedKeys`). Each line
  is `<key value>\t<kind>`. The GC's own `now` is the eviction time, carried in the file name.
  The file is written once through `tmp/` and renamed into place, like a record. One file per GC
  means two daemons collecting one box-wide store at once never write the same file.
- **Their own retention.** The tombstones live outside `records/`. They are no key, change no key,
  and are not counted against `MaxBytes`. Every GC applies their retention by whole files: files
  older than the store's TTL go first, then the oldest files until the rest fit 16 MiB, which is
  about 180,000 keys. An older fshw ignores the directory.
- **The miss reason** is a union, `EvictedKeys.Absence`: `NoTombstone` (never filed, or evicted
  longer ago than tombstones are kept) or `Evicted of Tombstone` (kind and when). Only the disk
  store's read produces it, and only for `KeyRead.NothingFiled`. `KeyRead` itself is unchanged, so
  no reader and no simulation changes.
- **Cost.** A process reads the tombstones on its first miss (one reader per store root, shared
  by every store it opens, since a verdict publication opens one per request), and again only
  when their directory's modification time moves, which happens when a GC adds or deletes a
  file (at most every 6 hours).
  Every other miss pays one `stat` and a hash lookup. A hit pays nothing.
- **Where the count is read: the daemon log.** Each evicted-key miss is one line,
  `outcome store: evicted-key miss: <kind> <key>, evicted by gc at <time>; <kind> evicted-key
  misses in this process: <n>`. Lookups happen in every daemon that reads the box-wide store, and
  GC runs in whichever daemon is due, so a per-daemon counter in `fshw status` would show one
  daemon's share and lose it on restart. Outcome analytics reads the store with no daemon, so it
  would need every miss written to disk on the read path. The daemon logs are where AUTOMATION-1765's
  measurement already came from: grep the line across them for a count per kind, and `sort -u`
  on the key for distinct keys.

**What it does not do.** It counts lookups of evicted keys. It does not log never-filed misses,
which are most misses (a fresh tree's checks). Their volume is the denominator only where a kind
already logs it, as check records do.

## 41. Amendment (AUTOMATION-2212): a watermark adopted from the box earns the baselines it vouches for

Between 2026-12-10 and 12-14 (fshw 0.14.0-alpha.167 and 168), intelligence's worker workspaces
logged 12 `stricter` check lines: today green, the lookup missing one to five `test:<project>`
requirements, nothing failing. The land workspace logged none. Each line came a few minutes after
the daemon's `box-baseline: adopted tree … run …` line: the checkout had restarted from the box's
retained green baseline (`tests.restartFromBoxBaseline`, AUTOMATION-1793), and its full-suite
ledger recorded that pass, filed by another checkout, as its watermark (`Origin.Box`). Today's
check was green relative to it.

**Cause.** §26 files a project's `test-baseline` only from a watermark run whose suites the
publication holds. A box pass ran in another checkout, so its suites are in no publication here,
and the shadow store is per checkout (§8). Each missing project was one this checkout had never
passed in full: its impact record of the tree was on file, and its baseline was not. A project
the checkout had passed in full earlier still had its old baseline, which is why some lines miss
one project and others five.

**Change.** The observation's watermark says who earned it (`ShadowVerdict.Watermark`): a `Run`
the verdict or the ledger names, or a `BoxPass`, when the ledger was adopted from the box and is
the run the green is relative to. A `BoxPass` files a `test-baseline` for every project the pass
names. The box retains only a pass (`BoxBaseline.retained`), so each of them passed in full in
that run, which is the fact a baseline records.

**Why this is not looser.**

- It files only baselines, which satisfy `check`'s impact alternative and never `confirm`.
- An own watermark the publication does not hold still files nothing. It may be a red full suite
  "accounted for", and a run the publication does not hold says nothing about which projects passed.
- A box ledger for a run other than the one the green is relative to is a plain `Run`.
- A configured project the box pass does not name earns nothing from it.

Today's selection is taken as given, as §19 takes it: whether the box pass vouches for the tests
this check skipped (`BoxProject.Vouched`) decides what today runs, and the shadow records what
ran. Guarded by `ShadowBoxWatermarkTests`; its first test was red before this change.
