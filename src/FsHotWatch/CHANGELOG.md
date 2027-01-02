# Changelog — FsHotWatch (core)

## Unreleased

## 0.10.0-alpha.143 - 2027-01-02

- fix: clearing one file's cached results finds a file whose path holds an `@` (`src/@types/x.fs`) (FSHW-246).
- feat: `ProjectInputs.declaredBy`, the files a project's build reads besides its compile items and project references:
  what it imports, and what its items name. `ProcessHelper.isToolNotRestored` says whether the SDK refused to run a
  local tool that is not restored (FSHW-246).
- fix: a coalesced (must-scan) native event also reports the files deleted in its window, the solutions and root build
  files at the top level, and the files a `fileCommands` pattern matches. It named only the F# inputs still there
  (AUTOMATION-1562).
- fix: deleting or renaming a file the watcher had no event for since it started is a change. It was dropped
  (AUTOMATION-1562).
- fix: the portable watcher (Linux, Windows) asks for a full refresh when the system reports lost events, and a rename
  reports the old name too. Lost events went unnoticed (AUTOMATION-1562).
- fix: an edit that reaches the daemon together with the echo of a preprocessor's rewrite is checked. The echo is told by
  the bytes the preprocessor wrote, no longer by the path alone (AUTOMATION-1562).
- fix: the changes of a batch that fails for any reason, its deadline included, run again with the next change. Only a
  batch whose project model kept changing kept them (AUTOMATION-1562).
- feat: `Ctrf.withRowsOf` replaces a report's rows with a later attempt's and counts its summary again, and
  `Ctrf.timeoutRerunDir` names where that attempt's files are kept (FSHW-231).
- fix: a file answered from the check cache reports that answer even when other contents of the file were reported since
  the answer was stored. After an edit was undone, the edit's errors could stay (AUTOMATION-1566).
- fix: a file's API signature names its declarations in source order. Where two records share a field name, or two unions
  a case, a later file gets the last one, so swapping them changes what it means, but the cached result of the later
  file was kept. Reordering a file's types or module functions now checks the files after it again; reordering the
  members of one type does not (AUTOMATION-1566).
- fix: a cached check is keyed by the compiler options of the projects its project references, such as `--define` and
  `--langversion`, and no longer only by their sources (AUTOMATION-1566).
- **One-time re-key:** `CheckRecordSchema` is now `fshw-check-semantics-v9`, since an earlier record holds a signature
  without the order. The first check under this release replays nothing (AUTOMATION-1566).
- fix: a run queued behind another plugin's run that waits for admission outside fshw, such as a test run behind a build in
  heavy-run's queue, no longer counts that time toward the wedge bound. The daemon stopped itself over the test run after
  65 minutes. Its status says `waiting for build, which is waiting for admission since …`, and `awaitingAdmission` in the
  status reply names the plugin in `behind`. A run silent for the bound after the admission is still stopped (FSHW-238).
- feat!: `PluginHost.AdmissionWait` and `PhaseStamp.AwaitingAdmission` say whose admission is awaited (`AwaitedRun`), and
  `SharedRunScheduler.ClaimOrQueue` takes the claiming plugin's name (FSHW-238).

## 0.10.0-alpha.142 - 2027-01-01

- feat: `FileErrorReporter.errorFileName`, the name of the file that holds what a plugin reported against a file
  (FSHW-225).
- feat: `ProjectGraphAccessor.ObserveProjectOptions` gives a plugin the compiler options of every project of the
  available model, as soon as the model is discovered (FSHW-229).
- fix: a scan is cancelled after `FSHW_VERDICT_DEADLINE_SEC` (60 minutes) without a file checked, no longer that long
  after it began. A cold scan of over an hour was cancelled while it was still checking, and started again (FSHW-228).
- feat: `DaemonOptions.ScheduleDeadline` and `PluginHost`'s `scheduleDeadline`, which arm the deadlines of scans and
  change batches (FSHW-228).

## 0.10.0-alpha.141 - 2026-12-29

- fix: a client's wait for a scan (`WaitForScan`) gives up after `FSHW_VERDICT_DEADLINE_SEC` (60 minutes) without
  progress, no longer that long after the call. Each file the scan checks counts as progress, and so does a plugin's own,
  such as the build the scan waits for. A cold scan of over an hour was cut off while it was still checking (FSHW-222).
- feat: `WaitGaveUpException`, a `TimeoutException`, is how a wait that reached its limit in the RPC layer ends. Its
  message names the wait and the limit (FSHW-222).
- feat: `PluginHost.NoteScanProgress` (FSHW-222).
- fix: a file saved while a scan and a build run is checked once, after the build. Its change batch checked it and its
  dependents beside the build, which then replaced the outputs they had read, and the scan checked them again. The batch
  now announces the edit at once and leaves the files to the scan (FSHW-209).
- fix: the time a run waits for admission outside fshw, such as a build in heavy-run's queue, no longer counts toward the
  wedge bound, nor toward the 60 minutes a check waits without progress. The daemon stopped itself after 65 minutes in
  that queue. A run that is silent for the bound after its admission is still stopped (FSHW-218).
- feat: `PluginCtx.AwaitAdmission`, with which a plugin says that its run waits for admission. A `running` status in the
  status reply has `awaitingAdmission` beside `quietElapsedMs` (FSHW-218).
- feat!: `PluginHost.RunningClock` and `RunningStamp` carry a `Phase` in place of `QuietFor` and `LastProgressAt`, and
  `PluginWedge.RunningHealth` and `TickAction` have a case for a run that waits for admission (FSHW-218).

## 0.10.0-alpha.140 - 2026-12-28

- feat: a stop's record says who asked for it (FSHW-214). In `.fshw/daemon-lifecycle.json` and a `cold-start` record's
  `startCause`, `stop-requested` has `requestedBy` beside it: `Shutdown` (`fshw stop`), `ReleaseIfSole` (a one-shot verb
  ending the daemon it started) or `in-process`. The token is unchanged, and a record without the field still reads.
- feat!: `DaemonLifecycle.ExitReason.StopRequested` carries a `StopRequester` (FSHW-214).
- feat: `IdleExit.overrideWindow`, the idle window `FSHW_IDLE_EXIT_MIN` gives a daemon, and `DaemonStop.StopRpc.name`
  and `tryOfName` (FSHW-214).
- feat: `TestEvidenceKey.digestEntries` and `TestEvidenceKey.DeclaredLabel` are public, so that a record of a project's
  declared reads can be checked against the `declared` label of its key (FSHW-213).

## 0.10.0-alpha.139 - 2026-12-27

- fix: a scan starts no type check while the build runs. It waited 10 minutes at most and could miss a build that had
  just begun, so a cold start with a long build checked files against outputs the build then replaced. A change batch
  still does not wait (FSHW-208).
- fix: a file already checked with the same inputs is not checked again because its record could not be filed yet. In a
  cold daemon each change batch, and then the scan, asked the compiler the same question again (FSHW-208).
- fix: `ProjectSnapshots.snapshotKey` names the sources of the referenced projects too. A check could join a running one
  that had read an older version of them, and take its answer (FSHW-208).

## 0.10.0-alpha.138 - 2026-12-26

- feat: the refusal "N verification obligation(s) remain pending" says how many are open of each kind (symbols, runtime,
  unanalyzable files, failures, coverage not ingested, recovery) and names the first three of each, with their project
  (FSHW-195).
- feat!: `OpenObligation` is new: one thing a passing run still has to verify (FSHW-195).
- feat!: `TestRunStarted` gains `Origin`, a `TestRunOrigin`: `Launched`, or `ReplayOf` the run a task-cache replay
  repeats. A replay is announced under a run id of its own, so a subscriber that reads a run's files needs the id of the
  run that wrote them (FSHW-166).
- fix: the scan after a daemon was stopped in mid-work no longer changes the time of any source file. It gave every
  source the moment of that stop plus 5 s, so files nobody edited read as newer than the build and the next `test-rerun`
  was refused as "stale build output". It now dates back only the project assemblies written while the stopped
  daemon's plugins were running, so the next build replaces those; a stop during a scan alone changes nothing (FSHW-172).
- feat!: `Interruption.Record` gains `Plugins`, and `Interruption.repair` takes the projects' assemblies in place of
  their sources and returns those it dated back (FSHW-172).
- fix: `OutcomeStore.Store.Gc` can run while records are filed: a key that gets a record after the collection read it is
  not evicted, and a record filed while its key's directory is being removed is filed all the same (FSHW-180).
- feat!: `OutcomeStore.GcRun` gains `AlreadyRunning`, since one process runs one `GcIfDue` per store at a time.
  `OutcomeStore.Wired` gains `RunCollection`, `Wired.diskBeside` is new, and `collectDue` and `Wired.disk` take a
  function of the whole `GcRun` (FSHW-180).
- fix: an event a plugin reports with `CompleteWithTimeout` is not stored in the task cache, so a timed-out lint or
  analyzer run of a file is not replayed as a failure (FSHW-190).
- feat!: `PluginCtx.WithholdFromCache` says that an event's report is no verdict on its inputs, and stores nothing for
  it (FSHW-190).
- fix: a scan or a change batch whose project model is replaced while a checked file's result is published starts again on
  the new model. It ended in `performScan failed: System.AggregateException ... ModelSupersededException`, and the check
  that asked for it had no verdict (FSHW-173).

## 0.10.0-alpha.137 - 2026-12-25

- feat: on macOS a daemon notices when file events stop reaching it, and logs why. Its stream also watches a directory of
  its own in the temporary directory, where it writes a small file at start and every minute. When that file's event is
  10 s overdue it warns `NO FILE EVENTS`, and a second stream tells an `fseventsd` that is behind for every process from
  a fault of this stream alone. It then logs whether the events came late, were dropped, or never came. Before, an info-level
  log held nothing at all (FSHW-170).
- fix: an exception in the file-event handler, which loses that event, is a warning in the log instead of a debug line
  (FSHW-170).
- feat!: `MacFsEvents.FsEventStream` is constructed only by `create` and `createExcluding`; `StreamCanary` is new
  (FSHW-170).
- fix: a per-worktree daemon whose managed heap passes 12 GB (three eighths of the memory, when that is less) while it
  type-checks pauses new checks, lets the running ones finish, releases what the checker keeps and goes on, logging
  `CHECK MEMORY` before and after. A cold scan used to keep every file's type-check for as long as it ran.
  `FSHW_CHECK_MEMORY_GB` sets another bound. Growth outside the .NET heap neither causes a pause
  nor is freed by one (FSHW-158).
- feat!: `DaemonOptions` gains `CheckMemoryBound`, `HostingSeams` gains `CheckMemory`, and `CheckPipeline` an optional
  `memory`; the module `CheckMemory` is new (FSHW-158).
- fix: `fshw rerun <plugin>` with no daemon running waits for the new daemon to discover the projects, then runs. It was
  refused with "no source files are registered yet", so `fshw rerun build`, the remedy `test-rerun` prints for stale
  build output, built nothing (FSHW-157).

## 0.10.0-alpha.136 - 2026-12-24

- fix: a daemon whose process footprint is above the memory the machine has (32 GB on a 32 GB machine), and still is once
  the footprint valve has settled, stops itself, busy or not, and logs `MEMORY CAP` with its footprint, heap, `gc
  committed` and the cap. One had grown to 102 GB: the valve only waited for it to grow by another quarter. A repository
  host does the same for all its sessions (FSHW-147).
- fix: `FOOTPRINT VALVE FIRED` also gives footprint, heap and `gc committed` read together right after the valve's first
  collection. The figures it gave were from the collection before, so memory allocated since was in the footprint and in
  neither GC figure (FSHW-147).
- feat!: `Watchdog` takes `stopForMemory`, and `age` in place of `release`; `releasingCollect` is now `ageFreeRegions`,
  without the full collection; `FootprintValvePolicy` gains `Cap`; `FootprintValveState.Stopping`,
  `FootprintValveStep.Stop` and `MemoryCapBreach` are new. `DaemonRpcConfig` gains `StopForMemory`, `RepositoryIpc.serve`
  a `stopForMemory` argument, `WorktreeSession` a `StopFor`, and `DaemonStop.StopCause`, `DaemonLifecycle.ExitReason` and
  `HostLifecycle.StopReason` a `MemoryCap` case (FSHW-147).
- fix: a file still red after the one re-check is checked by a new checker that shares no state with the daemon's before
  the verdict is graded. A false type error could survive the re-check, because the bad state was in the checker itself,
  and redden a land gate over a file that compiles. If the new checker reports nothing, the run is green and its record
  replaces the false one; if it reports an error, the file stays red. The log line gives both answers and the time the
  new checker took (FSHW-149).
- feat!: `SuspectRecheck.settle` returns `Settled`, and `Seams` gains `AskFresh`; `StillSuspect` says what each file
  holds (FSHW-149).
- fix: the one re-check of a suspect file asks the compiler, not the file's saved check record, and what the compiler
  answers replaces that record. The re-check used to drop the in-memory answer and then read the same record back, so
  one false type error reddened every later check of that tree, in this workspace and in its siblings (FSHW-142).
- fix: the scan after an interrupted shutdown re-stamps only the repository's own sources. It used to change the write
  time of package sources in the NuGet cache, which every checkout on the machine shares (FSHW-131).
- feat!: `Interruption.repair` takes the record it repairs and `RepoFiles.RepoFile`s, and returns nothing (FSHW-131).
- fix: a daemon call that ends cancelled now says which call it was and why, in the daemon log and in the error the
  client gets: `WaitForScan was cancelled: daemon shutting down (the repository root vanished)`. The client used to get
  only `TaskCanceledException: A task was canceled.`, and the log nothing. The client's exception is now a
  `RemoteInvocationException` (FSHW-129).
- fix: a client whose call ends cancelled with no reason from the daemon (an older daemon, or a cancellation outside the
  call itself) names the call and keeps the original exception: `GetStatus was cancelled, and the daemon gave no
  reason: A task was canceled.` (FSHW-129).
- feat!: `DaemonRpcConfig` gains `Stopping: unit -> DaemonStop.StopCause option`, why the daemon is stopping once its run
  has been cancelled (FSHW-129).
- fix: fshw no longer reads a file's `#nowarn` itself; what FCS reports is held against the file (FSHW-2). Our FCS
  applies the directives on a warm checker (dotnet/fsharp#20978), and fshw's own reading was wrong in three cases, each
  of which can turn a green check red, as the real compiler does: a genuine error under `--warnaserror+` whose code the
  file names in `#nowarn`, a code turned back on with `#warnon`, and a `#nowarn` quoted inside a string. The `FCS FAULT`
  log lines and the second check on a fresh checker are gone. **One-time re-key:** `CheckRecordSchema` is now
  `fshw-check-semantics-v8`, since an earlier record left such a code out.
- feat!: `FcsSuppression.blockingErrors` takes the host's suppressed codes (`Set<int>`). `parseNowarnCodes`,
  `promotedBy`, `Suppression`, `FcsDiagnosticFilter.nowarnFaultCodes`, `FileCheckResult.suppression`,
  `ownSuppression` and `ownDiagnostics`, and `CheckPipeline`'s `freshChecker` argument are removed (FSHW-2).

## 0.10.0-alpha.135 - 2026-12-22

- fix: a daemon whose process grows past half the memory the GC may use (16 GB on a 32 GB machine) while its heap stays
  under half of that now logs `FOOTPRINT VALVE FIRED`, collects, and gives the free memory the GC was keeping back to
  the system; two minutes later it logs what that freed (FSHW-132).
- feat: the watchdog heartbeat reports `footprint` (what the operating system charges the process) and `gc committed`
  beside `heap`. `heap` is the heap as the last collection left it, so it read 6.3 GB in a 39 GB process (FSHW-132).
- feat!: `OperationWatchdog.ResourceReading` gains `FootprintBytes` and `CommittedBytes`; `ProcessFootprint.read` is new
  (FSHW-132).
- fix: the daemon no longer stops itself over a slow run that is still working. The wedge bound
  (`FSHW_PLUGIN_WEDGE_SEC`, else 65 minutes) counts from a Running plugin's last progress (a finished subtask, a test
  result, or its test host using CPU), not from its start. A plugin silent for the bound is still stopped and named,
  now as `WEDGED: started …, no progress and no completion in …` (FSHW-130).
- fix: a check's wait with no client timeout (`FSHW_VERDICT_DEADLINE_SEC`, else 60 minutes) counts from the last
  progress any plugin made, and says `without progress` when it gives up. A client's own timeout still counts from the
  call (FSHW-130).
- feat: `PluginCtx.ReportProgress` says that a plugin's run made progress; `EndSubtask` and `EmitTestProgress` say it
  themselves. The status reply carries `quietElapsedMs` beside `awakeElapsedMs` (FSHW-130).
- feat!: `PluginHost.AwakeAgeOf` is replaced by `RunningClockOf`, and `RunningAwakeStarts` by `RunningStamps`;
  `DaemonRpcConfig.WaitForAllTerminal` takes a `WaitBound`; `PluginWedge.classifyAge` is replaced by `classify`
  (FSHW-130).
- fix: a daemon that stops itself over a wedged plugin no longer leaves an interruption record calling it "a requested
  stop". `.fshw/interrupted.json` now names the daemon's stop cause, and `Interruption.describe` says it: a wedge gives
  the plugin, the wedge sentence and what it waited on, a signal its name, an RPC stop its caller. A record an older
  daemon wrote without a cause still reads (FSHW-128).
- feat!: `Interruption.Record` carries `Cause: Interruption.RecordedCause` (`Stopped of DaemonStop.StopCause`, or
  `Unrecorded`), `DaemonStop.StopCause.Wedged` carries the wedge monitor's recovery message, `DaemonOptions` gains
  `WedgeMonitor: PluginWedge.MonitorTiming` (default `PluginWedge.ambientTiming ()`, so `FSHW_PLUGIN_WEDGE_SEC` still
  sets the bound), `DaemonStop.describe` gives a cause without `line`'s prefix, and `PluginWedge.createMonitor` is gone: `createMonitorWith` takes the period (FSHW-128).

## 0.10.0-alpha.134 - 2026-12-19

- fix: `check` no longer blocks until its hour-long bound when no plugin is `Running`, no work is owned and nothing has
  published evidence for the current project model, including a plugin never triggered and left `Idle` (FSHW-119).
  After 60 seconds idle like that, the verdict wait answers
  without evidence, the daemon log names the model generation that went unanswered, and the receipt gate refuses the
  answer (exit 2, "no evidence receipt … at project model generation N") instead of grading it green. A plugin still
  `Running` keeps the wait to its bound.
- feat: a `cold-start` record after an idle exit that memory pressure brought forward names it as `startCause` kind
  `memory-pressure-idle-exit`, with `fullWindowMin`, `windowMin` and `forwardMs` beside it. An exit at the full window
  stays `idle-exit` (FSHW-87).
- feat!: `DaemonStop.StopCause.IdleExit` and `DaemonLifecycle.ExitReason.IdleExit` carry an `IdleExitWindow` (`Full`, or
  `PressureShortened` with its `PressureShortening`), and `IdleExit.IdleExitDeps.Shutdown` is handed that window
  (FSHW-87).
- fix: the scan after an interrupted shutdown re-stamps the sources to the moment of that shutdown, not to the present,
  so an artifact compiled since then is no longer reported stale (FSHW-95).
- feat!: `SharedResourceState.Invalid` carries an `Unusable`: a failure's reason, or the stale outputs a build left, which
  `SharedResourceState.recheck` asks the disk about again (FSHW-95).
- feat!: `StaleArtifacts` holds `StaleArtifact` and `StaleReason`, moved here from `FsHotWatch.Build`, with each file's
  path and time. `IProjectGraphReader.GetMaxSourceMtime` is replaced by `GetNewestSource`, which names the file
  (FSHW-95).
- fix: `fshw format` on a daemon that has not yet discovered its projects waits for them instead of answering
  `formatted 0 of 0 files`, and is refused when no file was offered because discovery failed or never completed. A
  format that faulted is refused too, with the failure (FSHW-83).
- feat!: `DaemonRpcConfig.FormatAll` returns a `Result`: what the pass did, or why it was refused (FSHW-83).
- fix: concurrent writers no longer write over each other's lines in `.fshw/runs.jsonl` and `.fshw/build-timings.jsonl`:
  each record is one `O_APPEND` write of its whole line (FSHW-72).
- feat!: `TestsErrored` carries a `HostAbort` (refused arguments, ended with its last output, or not usable) instead of a
  reason string (FSHW-79).
- feat!: `TestEvidenceStore.CoverageBlob.Content` is a `PackedReport`, the report gzip-compressed, instead of its text.
  `PackedReport.ofFile` relativises and compresses a report as it reads it and `PackedReport.writeTo` writes it bound
  to a checkout, neither ever holding the text whole (FSHW-54). The stored format is unchanged.
- fix: `.fshw/runs.jsonl` records a `build` or `test-prune` run only for a `Running` interval. Each file `test-prune`
  analysed or replayed from cache was recorded as a run too, a replay with the duration of the analysis it replayed, so
  a scan of an unchanged tree left one record per source file (FSHW-67).


## 0.10.0-alpha.133 - 2026-12-15

- FSHW-1: a `cold-start` run record names why the daemon started (`startCause`): a first start, an idle exit, a
  crash or kill, a config or binary change, a stop on request, a signal, and the daemon's own stops. Each daemon
  marks `.fshw/daemon-lifecycle.json` running as it starts and leaves its reason there as it stops; a CLI restarting
  it for a changed config or binary leaves its reason first. `RunRecords.Trigger.ColdStart` now carries the cause,
  `scanRun` takes a `ScanTrigger`, and `FSHW_RUN_TRIGGER=cold-start` is no longer a caller's trigger.

## 0.10.0-alpha.132 - 2026-12-13

- FSHW-8: a library with reflected definitions has one output identity in every checkout


## 0.10.0-alpha.131 - 2026-11-30

- feat: a finished run record names its `host` (the machine it ran on), as a killed run's already did; `fshw runs`
  prints it (AUTOMATION-2045).

- feat: `RunRecords` (AUTOMATION-2043, ADR-083): one `fshw-run-v1` record per build, check and test run in
  `.fshw/runs.jsonl`. The daemon records each full scan (`cold-start`, `forced-scan`) and each `build` or `test-prune`
  run an edit started while no check held a claim.
- feat: `BuildTimings`: each build's restore and per-project `CoreCompile` time, read in process from the build's
  binary log, in `.fshw/build-timings.jsonl`.

## 0.10.0-alpha.130 - 2026-11-29

- AUTOMATION-1561: the scan re-discovery fingerprint covers root build and imported Directory.Build files


## 0.10.0-alpha.129 - 2026-11-25

- feat: `Restart.Selection.RebuildsFromBox(tree, differing, nonSource)` (AUTOMATION-1793 step 2b): a restart with no full
  pass of its own that would rebuild its index from the box's retained tree. Idle-exit's AUTO window treats it like
  `SelectsCorrectly` (5 minutes) and its log line names the tree and the distance.

## 0.10.0-alpha.128 - 2026-11-23

- fix!: a per-file cache replay's status summary is the plugin's own (AUTOMATION-1836). The framework used to write
  one for every plugin from the error ledger (`N findings (…); E files examined, R replayed from cache`), so a warm
  test-prune whose replayed symbol analyses replaced its test verdict read exactly like a linter: a replayed test
  result could not be told apart from no test result. `IFileReplayState` gains `ReplaySummary: FileReplayTally ->
  string`, asked of the state the replay left with the run's tally (`FileReplayTally`: `Examined`, `Replayed`); the
  framework adds only ` (cached)`. A state with no replayed summary gets no status from a completed per-file replay
  (its replayed findings still land in the ledger), and a failed one reports the failure the run stored.
  `EarnedEvidence.Results` exposes the per-project results of the run that earned it. **Breaking:**
  `IFileReplayState` implementers must add `ReplaySummary`; `PluginHostServices.GetPluginDiagnostics` and the
  internal `ledgerSummary` are removed (nothing reads them).

## 0.10.0-alpha.127 - 2026-11-22

- refactor!: `ReferencesShadowReport.fs` (~1,280 lines) is split in two (AUTOMATION-1816 step 2b): the model stays in
  `ReferencesShadowReport`; its JSON forms and files move to the new module `FsHotWatch.ReferencesShadowJson`. No
  behaviour change and the JSON written is byte-for-byte the same. **Breaking (paths only):** the schema and command
  literals, `Report.toJson`/`tryOfJson`, `Summary.toJson`/`tryOfJson` (`Summary.ofReport` stays), `Servable`,
  `PluginReply`, `SpotCheckRequest`, `SpotCheckReply`, `TestPruneRequest`, `SelectionsReply`, `RetainedReports`,
  `reportsDirectory`, `summaryPath`, `write` and `readSummaries` are now reached through `ReferencesShadowJson`.

- feat!: every recorded night's spot-check mismatches roll up (AUTOMATION-1816 step 2b). `SpotCheckCounts` keeps the
  mismatched files by name (`Mismatched`, `"mismatched"` in the summary line; `Mismatch` is now their count), and
  `SpotCheckRollUp.ofSummaries` reads every summary line into nights compared, files sampled, and each mismatch's
  night (run and time), plugin and file: all of `references-shadow.jsonl`, not only the retained reports.
  **Breaking:** `SpotCheckCounts.Mismatch` is a member over `Mismatched: string list`.

- feat!: test-prune may refuse S' (AUTOMATION-1816 step 2b). `SelectionsAnswer` is `Selected of Selections` or
  `Refused of reason`, and `SelectionsReply` speaks it (schema `fshw-references-shadow-selections-v2`, `"result"`).
  A refusal files the test-prune comparison as `TestPruneSection.Invalid` / `TestPruneSummary.Invalid` with its
  reason (`"result": "invalid"` in the report and summary): a defect signal, apart from `NotCompared`, and never a
  gate failure. **Breaking:** `SelectionsReply.toJson` takes and `tryOfJson` returns a `SelectionsAnswer`.

- feat!: the nightly shadow's SPOT-CHECK of `sameKey` files (AUTOMATION-1816 step 2b). `ReferencesShadowReport` gains
  `SpotCheckSize` (50), `Recheck` (a live FCS check, never from a filed record), `SpotOutcome` (`Equal`, `Mismatch`
  of cached and recomputed findings, `NotRecomputed` with why), `SpotChecks` (the seed and each plugin's sampled files
  with their outcomes), `SpotCheck.sample` / `compare` / `run` / `counts`, the `references-shadow-analyzers-spot-check`
  and `references-shadow-lint-spot-check` command names and their `SpotCheckRequest` / `SpotCheckReply` wire formats.
  `PluginHost.Recheck` (installed by the daemon from its pipeline's `CheckFileLive`) is the live check plugins
  recompute on. Record and compare only: nothing recomputed is reported, filed or served. **Breaking:** `Comparison`
  gains `SpotChecks` and `SummaryCounts` gains `SpotChecks` (`"spotChecks"` in the report and summary).

- feat!: `ReferencesShadowReport` gains the `sameKey` outcome (AUTOMATION-1816 step 2b): a servable file this run keyed
  by the very key reuse would have read. `confirm --fresh` bypasses no plugin result cache, so that run's result may be
  the cached entry itself; it is reported apart and counted as neither equal nor unverifiable (`Counts.SameKey`,
  `PluginComparison.sameKeyFiles`; `"sameKey"` in the report and summary). **Breaking:** `Reused`, `FileOutcome` and
  `Counts` gain `SameKey`.

- feat!: `TaskCache.DisplacementCapturingTaskCache` keeps, for named plugins, the per-file entries a write displaces
  WITH THEIR KEYS (read before the write is handed on, since the file store deletes them), and
  `FileTaskCache.EntriesOf` lists one plugin and file's entries with their keys. With `cache.nightlyShadow` on, the
  daemon puts lint's entries under it (below the toolchain scope) and hands lint `Daemon.Displacement`. Record only:
  nothing read, written or served changes. **Breaking:** `ReferencesShadowReport.UnverifiableReason` gains
  `DisplacedKeyDiffers` (the displaced entry was filed under another key than the reused one).

- feat: with `cache.nightlyShadow` on, the daemon answers `references-shadow-servable`: the files the references key
  would have served since it started, with their recorded signatures (AUTOMATION-1816 step 2b).

- feat!: `ReferencesShadowReport` test-prune: `Selections` (S, S', differing and unverifiable analyses, the impact-DB
  copy) with the `TestPruneRequest` and `SelectionsReply` wire formats; `compareTests` takes a `Selections`.
  **Breaking:** `TestPruneComparison` and the summary's `TestPruneCounts` replace `ImpactDbCopyBytes` (0 for none) with
  `ImpactDbCopy` (`NotCopied`, or `Copied(bytes, milliseconds)`) and add `UnverifiableAnalyses`.

- feat!: `ReferencesShadowReport` gains the wire formats the nightly shadow's commands speak (`Servable`, the files the
  references key would have served; `PluginReply`, one plugin's comparison), `comparePlugin`, and the `NoReusedKey`
  unverifiable reason (reuse would have read no key: the record names no used signatures, or the plugin keyed nothing for
  the file). **Breaking:** `ServableFile` and `UsedSignaturesKey` move from the internal `AlternativeKeys` into the
  public `ReferencesShadowReport`, so plugin assemblies can read them.

- feat!: `cache.nightlyShadow: {"landHost": "<host>"}` (AUTOMATION-1816 step 2b), off by default and refused unless
  `cache.referencesKey` is `"shadow"`: each settle also collects every file the references key would have served,
  with the FCS and used signatures its record names (what reuse would key each plugin's result by). It changes nothing
  a scan checks, stores or serves. **Breaking:** `ReferencesKey.Shadow` carries a `NightlyShadow` (`Off` or
  `OnLandHost`).

- feat: `ReferencesShadowReport`, the report model of AUTOMATION-1816 step 2b's output-level shadow (record and
  compare only; not yet produced by any run, and nothing reads it to decide anything). Per shadow-servable file and
  plugin (`analyzers`, `lint`): `equal`, `mismatch` (both normalised finding lists: rule, line, column, severity,
  message) or `unverifiable` (`no-reused-entry`, `config-changed`). For test-prune: tests outside S' (the selection
  the stale analyses would make) that failed or changed outcome since the watermark run, split into `attributable` (in
  the fresh selection S) and `selectorMiss`; a quarantined test that stays red is not a change, and an unstable one
  (flaky, timed out, cancelled) is listed as `flakyChanged`, not counted; `differingAnalyses` and the temporary
  impact-DB copy's size. Off the land host the result is `hostMismatch`, with no per-file counts. Written to
  `.fshw/references-shadow/<runId>.json` (the last 30 kept) with one summary line in `.fshw/references-shadow.jsonl`.
  ADR-079 records the design, the rejected land-time capture and the blind spot.

- feat: AUTOMATION-1816's alternative-upstreams records move from each workspace's `.fshw/cache/alternative-keys/`
  into the box-wide outcome store as kind `alternative-upstreams` (step 2b), so a daemon in any workspace on a host
  reads what a land's daemon filed. One record per key: a rewrite supersedes it. GC drops a record not rewritten
  within 14 days whatever the store's own TTL, and its usual byte budget applies. A daemon moves an existing
  per-workspace directory in once at start (each record dated by its file's last write, damaged files dropped) and
  deletes it.

## 0.10.0-alpha.126 - 2026-11-21

- fix!: the record audit judges an INDEX kind by its answer only (AUTOMATION-1841). `options-inputs` and
  `options-portable-inputs` are keyed by the request, not by content: each evaluation appends what that request read
  on the tree of the day, so an older record under the key describes an older tree. The audit compared every stored
  record with the clean recompute and flagged those older ones as mismatches, although the newest record (the only
  one ever served) agreed; the nightly audit false-alarmed three nights running. `AuditKind` gains
  `Judged: Judged` (`EveryRecord` for content-keyed kinds, unchanged; `AnswerOnly` for the two index kinds), and a
  difference in an index kind's newest record is still a mismatch. A mismatch report now also names the kinds that
  compared nothing (`; also VACUOUS: options (...)`), so a vacuous kind is never hidden behind a mismatch. Both
  index records are now filed as their key's only record (`Through.supersede`), so the store keeps no superseded
  index history either.

## 0.10.0-alpha.125 - 2026-11-21

- fix: a preprocessor pass offered no file it processes no longer reports `rewrote 0 of 0 file(s)` (AUTOMATION-1840).
  Every production `confirm --fresh` of 2026-11-20/21 printed `format: rewrote 0 of 0 file(s)` although its scan
  had judged the whole registered tree (`rewrote 0 of 3206`): a later change batch holding no F# file ran the pass
  over nothing, and its line replaced the scan's as the status the verdict prints. Such a pass now says
  `<name>: this pass had no file to process; its last pass over files: <that pass's line>`, or that no pass has had
  a file yet.

## 0.10.0-alpha.124 - 2026-11-21

- feat!: the REFERENCES key runs in shadow behind `cache.referencesKey: "shadow"` (AUTOMATION-1816 step 2), off by
  default. Step 1 showed the references key (a file's bytes, options and toolchain, plus only the files its last
  stored check resolved symbols in) would have served 71% and 93% of a consumer's misses on two migration lands; that
  counts entries that EXISTED, not verdicts that would have been RIGHT. In shadow it never serves: every file is still
  checked cold. Each alternative-key record now also carries the stored check's verdict
  (`fshw-alternative-upstreams-v2`: its own diagnostics, `fcsCheckSignature`, `usedSignaturesHash`, API signature), and
  for every no-entry miss the references key would have served, the next settle compares that verdict with the cold
  check's. A scan's `scan-metrics.jsonl` record gains `referencesShadow` (null with the key off): `wouldServe` (equals
  `noEntryReferencesUnchanged`), `agreed`, `disagreed`, `unverified` (`noCachedVerdict`: the record was filed with the
  key off; `noColdVerdict`: the cold check was not stored), `heldBytesPeak`, and `disagreements`, one per file, naming
  the facets that differ and the checks they decide (`compiler` for diagnostics and the API signature; `analyzers`,
  `lint` and `test-prune` for `fcsSignature` and `usedSignatures`, which each of them keys a file's result by). The
  shadow's only memory is the cold verdicts held from each check to the next settle (736 bytes a file on a 64-bit CLR,
  dropped at the settle); `heldBytesPeak` is that exact accounting. **Breaking:** `IAlternativeKeyStore` reads and writes an
  `AlternativeRecord` (step-1 records still read, as `Upstreams`); `CheckCacheSetup.On` and `CheckCacheRecord.On`
  carry a fourth and third component (`ReferencesKey`, `ReferencesShadowRecord`); `CheckCacheRecord.ofScan` takes a
  `ScanCache`; `CacheTally` has a `ReferencesShadow` field. Older scan-metrics lines still parse.

## 0.10.0-alpha.123 - 2026-11-20

- feat!: a scan's `scan-metrics.jsonl` record says how many of its `noEntry` misses an alternative check-result key
  would have served (AUTOMATION-1816, measurement only). A consumer's lands miss 919 to 2,570 lookups each, every one
  `noEntry`, because a file's key names the TEXT of every file before it, so a body edit to an early file (a generated
  schema file on every migration) re-keys everything after it. Three new top-level fields beside `cacheMissReasons`:
  `noEntrySignatureUnchanged` (the miss would have hit had each upstream file been named by its API signature, in the
  same scope as today's key), `noEntryReferencesUnchanged` (the same, over only the files the stored entry's check
  resolved symbols in; it includes the signature-unchanged misses) and `noEntryAlternativeUnknown` (nothing recorded to
  compare with: an entry stored by an older fshw, bytes or options never stored, references that could not be
  described). Null with the cache off. With the cache on, each stored entry's alternative upstreams are recorded in
  `.fshw/cache/alternative-keys/` when the pipeline settles, keyed by the file's bytes, options and toolchain, and a
  later daemon's misses are compared with them at its settle. They reuse the signatures and the used-symbol walk
  (`CacheInputs.usedDeclarationFiles`) the daemon already computes; nothing is re-checked. **No cache key, lookup or
  stored entry changes; nothing is served by an alternative key.** **Breaking:** `CheckCacheRecord.On` carries
  `CacheMissReasons * NoEntryAlternatives`, and a line with reasons but no alternative counts reads as the new
  `OnBeforeAlternatives`; `CacheTally` has a `NoEntryAlternatives` field. Older lines still parse.

## 0.10.0-alpha.122 - 2026-11-19

- feat!: a scan's `scan-metrics.jsonl` record says why its check-result cache missed (AUTOMATION-1816). A consumer's
  lands each logged ~2,500 misses and 0 hits against ~3,000 stored entries, and the record carried only the count, so
  a series of all-miss scans could not tell a wrongly keyed cache from project outputs that keep moving. With the
  cache on, the record now carries `cacheMissReasons` (`noKey`, `noEntry`, `parseOnly`, `outputsMoved`, all four
  always present; they sum to `cacheMisses`) and `cacheTopMovedOutputs`, the up-to-10 repository-relative outputs
  that `outputsMoved` misses named most, as `{output, misses}`, most misses first, ties by output. Both are null with
  the cache off. They come from the same `CacheTally` the scan's `check-result cache:` log line reads
  (`CacheMissReasons.ofTally`). **Breaking:** `ScanSample.CheckCache` is a `CheckCacheRecord` (`Unrecorded`, `Off`,
  `OnBeforeReasons` for an "on" line written before the reasons existed, or `On` with the reasons) instead of a
  `bool option`. Older lines still parse. No cache key changes.

- test: the `tests.traces` integration test's scratch build is hermetic and diagnosable (AUTOMATION-1784). On a
  degraded CI runner its restore waited minutes on nuget.org, then the build was silent until the 10-minute kill, with
  nothing in the failure but "Restored" lines. The scaffold now turns NuGetAudit off (no vulnerability-database
  fetch) and pins FSharp.Core and xUnit to `Directory.Packages.props`' versions, so the restore needs nothing the
  repository's own restore did not fetch. The build runs through `ProcessHelper.runProcess`, so the MSBuild discovery
  variables an earlier daemon test leaks into the test process never reach it (docs/leaked-msbuild-env-bug.md), and at
  `-v:n -clp:ShowTimestamp` with a binlog in the scratch root; a failure or timeout names the binlog and quotes the
  last 80 timestamped lines. Test code only: no product, record or cache key changes.

- fix: the deps gate retries a restore that raced an absent `project.assets.json` once the assets are back (AUTOMATION-1785).
  Its restore could report success while an external `dotnet restore --force` had the assets file deleted, so the gate
  failed fast with "still missing". The gate attempts one restore per stale state, and that state was the dependency
  signature alone, so when the assets returned it skipped the project for good and kept a stale FS0039 until the daemon
  restarted. The attempt key is now the signature plus the assets file's content hash, or absent (`RecoveryAttempt`,
  `AssetsState`); `evaluateProject` takes `assetsState` in place of `assetsPresent`. The tracker keeps every state it
  attempted until the project is healthy again, so an assets file flapping between two states earns at most two
  restores, not one per flip. ADR-008 amendment (2026-11-18). The attempt key is in memory only: no record or cache key
  changes.

- api: `DaemonOptions.MaxConcurrentChecks: WorkScheduler.CheckConcurrency` sets how many checks a per-worktree daemon
  admits at once (AUTOMATION-1779); `DaemonOptions.defaults` keeps one per processor. `CheckConcurrency` is a positive
  count, built only by `CheckConcurrency.tryCreate` or as `CheckConcurrency.processorCount`. **Breaking:**
  `CheckPipeline`'s optional `maxConcurrentChecks` is now a `CheckConcurrency` instead of an `int` clamped to at least 1.

## 0.10.0-alpha.121 - 2026-11-18

- **behaviour change:** a `SupervisedWork` request's receipt is set by the writer right after the publication that
  retires it, before anything can read that retirement as rest (AUTOMATION-1781). It was set by the finishing worker a
  few statements later, after the store's writer had moved on, so a reader on another thread could see rest with the
  receipt still unset: AUTOMATION-1780's class, below the async simulation's atomic step. Requests retired by a worker
  fault (a successor's failing `beginWork`), and queued requests refused by `Close`, have their receipts set the same
  way. `PluginWorkOwner.Store` gains `ChangeThen` (the synchronous `ChangeAsyncThen`) and `onPublished`, which sees
  every publication on the writer after its effect and before its reply settles; production passes `ignore`, and
  tests check invariants there. No record or cache key changes.

- **behaviour change:** rest now implies every debounced receipt has settled (AUTOMATION-1780). A `DebouncedWork`
  cohort stays owned (the host reads busy) until its receipts are set: a cohort the supervisor owns is held in a new
  `Settling` list until its request's outcome is set on its receipts, and a refused, abandoned or closed cohort's
  receipts are set by the change that takes it out of input. Receipts are set by the writer right after that change's
  publication, before anything else runs: `PluginWorkOwner.Store.ChangeAsyncThen` runs such an effect. Until now a cohort's receipts settled one
  continuation after its request retired, so `WaitForRest`, `WaitForComplete` or idle exit could see rest with a
  receipt still unsettled (482 times over the async simulation's 1,000 histories): a caller that waited for rest and
  then read its receipt could find it pending. No current consumer did; the simulation now asserts the contract. A
  caller woken by its receipt finds the cohort retired; a reader that sees the retirement finds the receipts set, on
  the pool but for the few statements that set them.
  No record or cache key changes.

- refactor: `PluginWorkOwner.Store` takes its timing sources as one capability, `AsyncRuntime.Runtime` (AUTOMATION-1695).
  The store's posted writer was dispatched through a constructor function and its synchronous caller's wait was a
  direct `GetResult`; both now go through `Runtime.Dispatch` and `Runtime.Wait`, so a deterministic simulation can
  decide every writer interleaving and report a wait that could never settle instead of hanging. `AsyncRuntime.pool`
  is today's behaviour: a thread-pool work item and this thread's own wait. No behaviour change; no record or cache
  key changes.

- refactor: `SupervisedWork` takes every timing source from its store's `AsyncRuntime.Runtime` (AUTOMATION-1695).
  Its worker tasks (`Task.Run`), fault and cancellation continuations (`ContinueWith` on the default scheduler), the
  cancellation request itself (`CancelAsync`), deadline timers, the worker's blocking run of its work
  (`Async.RunSynchronously`) and its bounded waits now go through `Runtime.Scheduler`, `Runtime.Cancel`,
  `Runtime.Schedule`, `Runtime.RunSynchronously` and `Runtime.Wait`. `Queue` loses its `scheduleDeadline` argument
  (its store's runtime arms deadlines), `execute` takes the runtime in place of a scheduler, and `waitWithin` takes
  the runtime whose wait keeps its bound. `AsyncRuntime.pool` is exactly the previous behaviour. No record or cache
  key changes.

- refactor: `DebouncedWork` takes its debounce timers (`Runtime.Delay`, in place of `Task.Delay`), the continuation
  chain that admits cohorts in order (`Runtime.Scheduler`, in place of the default scheduler) and its bounded waits
  from its store's `AsyncRuntime.Runtime` (AUTOMATION-1695). `Queue` loses its `delayTask` argument; tests set a
  store's `Delay` instead. `AsyncRuntime.pool` is exactly the previous behaviour. No record or cache key changes.

- test(rules): FSHW-TIME-001 — a simulated module reaches no timing source directly (AUTOMATION-1695).
  `PluginWorkOwner`, `SupervisedWork` and `DebouncedWork` are now driven by seeded deterministic simulations
  (1,000 histories per module in CI, a fixed regression list, and 100,000 fresh seeds every night; ADR-078). That
  only removes timing flakes while every timing source in those three files goes through their store's
  `AsyncRuntime.Runtime`, so the house rule is: no pool, timer or blocking call outside `AsyncRuntime.fs` in a
  simulated file. FSHW-TIME-001 (`analyzers/FsHotWatch.Rules`, run by the check's analyzer pass) enforces it in
  `PluginWorkOwner.fs`, `SupervisedWork.fs` and `DebouncedWork.fs`: it flags `Task.Run`, `Task.Delay`,
  `TaskScheduler.Default`, anything on `ThreadPool`, the `Async` starters and `RunSynchronously`, `Thread.Sleep`,
  `CancelAsync`, `CancelAfter`, a constructed `Timer`, and a `ContinueWith` that does not name `runtime.Scheduler`.
  `AsyncRuntime.fs`, where the pool lives, and every other file are out of its scope; the three modules are silent
  under it. No record or cache key changes.

- test(rules): FSHW-ROOT-001 — a test touches disk only under a root it alone owns (AUTOMATION-1775).
  Three flakes in one week had one shape: a test touched a place another test, or the build, was changing at the
  same time (a repo-wide walk racing TestPrune.Trace.Tests' scratch, AUTOMATION-1671; a leftover daemon rebuilding
  bin/, AUTOMATION-1746; a deleted project's build output, AUTOMATION-1717). Every test now takes its scratch space
  from `TestRoot` (tests/FsHotWatch.Tests/TestRoot.fs, linked into every test project) and reads the real repository
  only through `RepositoryTree`, `TestBinary`, `BuildOutput` and `NuGetCache`. The new analyzer assembly
  `analyzers/FsHotWatch.TestRoots`, scoped like FSHW-WALL-001, flags any other reference to the shared temp
  directory, `__SOURCE_DIRECTORY__`, `AppContext.BaseDirectory`, the user's home or the process working directory
  in a test source. Base rate on main d5a441ae: 444 findings (443 in the gate's scope); on this tree: 0 outside a
  reasoned `// FSHW-ROOT-001 ok:` marker. Not flagged, by design: `<assembly>.Location` (a file already loaded) and
  string literals. This repository's verdict inputs gain `analyzers/FsHotWatch.TestRoots`, so its stored verdicts
  re-earn once; no product record or cache key changes.

- feat: a lookup that misses because GC evicted its key now says so in the daemon log, per record kind (AUTOMATION-1765).
  Until now an evicted key and a never-filed one missed alike: GC logged counts per kind and no key names, and the
  TestPrune analysis lookup logged nothing, so how many evicted testprune-analysis keys were looked up again could not
  be counted. Each GC that evicts keys now writes a tombstone file, `evicted/<ticks>-<nonce>.tsv` under the store root
  (one line per key: the key value and its kind), kept by its own retention (the store's TTL, then 16 MiB, oldest file
  first) and outside the byte budget. A lookup that finds nothing filed reads the tombstones (once per GC; otherwise one
  `stat`) and, for an evicted key, logs `outcome store: evicted-key miss: <kind> <key>, evicted by gc at <time>; <kind>
  evicted-key misses in this process: <n>`. No record or cache key changes, and the records' layout is unchanged: an
  older fshw ignores `evicted/`. ADR-059 §40.

- fix: the portable options shadow reads a checkout's build output as the root-keyed key has since ADR-076 (AUTOMATION-1684).
  It keyed every probe of `bin/` and `obj/<Configuration>/` and every listing entry naming them, so a built checkout and
  one never built never shared a portable key, although their options agree (a real MSBuild evaluation of one project
  in two checkouts, built and fresh, now matches and agrees: `OptionsShadowBuiltFreshTests`). The shadow now indexes
  what `FiledInputs` keys and records the projects' build-output directories (`buildOutput`), which a listing's state
  does not name (`OptionsRecords.listingStateExcluding`). Shadow only: the portable kinds re-key
  (`fshw-options-portable-inputs-v2`, `fshw-root-token-v2`), so a repository running the shadow files its portable
  records once more; no serving key and no root-keyed record changes.

- fix: the portable options shadow compares `MSBuildAllProjects` as a set, sorted on both sides (AUTOMATION-1684).
  MSBuild puts the most recently modified import first, so the order follows file change times: the 3 cross-checkout
  key matches the shadow logged on intelligence all disagreed there and nowhere else. No check reads it (Ionide's
  mapping to FCS options gives equal options for either order, which a test pins). Shadow only: no record and no key
  changes. A different set of imports still disagrees.

- fix: an audit given `--store` audits test evidence instead of reporting it falsely vacuous (AUTOMATION-1767).
  With `--store`, `RecordAudit.resolve` named no audited evidence store, and test-evidence was then compared over an
  EMPTY list: it read VACUOUS "the clean store holds no key of this kind" while the clean store held its keys. A store
  a cache home files (`<home>/cache/outcomes/<namespace>/v1`, parsed as a `CacheHomeStore`, never by string
  replacement) now brings the evidence store beside it (`<home>/cache/evidence/<namespace>/v1`), on the audited side
  (`--store`) and the clean side (`--clean`) alike; `Request.Evidence` (`--evidence`) names the audited one outright.
  A side that names none makes test-evidence NOT AUDITED, a finding of its own: `Report.NotAudited` holds each such
  kind and why (which side, and what to pass), beside `Kinds`, not in it, since it has no counts. It is not vacuous
  (it never looked), but like vacuous it is no answer: `RecordsVerdict` is `Vacuous` and the exit code 3. An empty
  clean evidence store is still VACUOUS. BREAKING: `Stores.AuditedEvidence`/`CleanEvidence` and
  `Setup.AuditedEvidence`/`CleanEvidence` are an `EvidenceStore` (`At of directory | Unnamed of why`), not a
  `string option`, and `Report` has a `NotAudited` field.

- test: PluginWorkOwner's Linux branch floor is 100 again, with every Store writer interleaving reached on purpose
  (AUTOMATION-1601). The internal `Store` takes the function that dispatches its posted writer (the parameterless
  constructor still uses the thread pool), and tests run that writer inline, hold it, or start it while a synchronous
  caller is writing. Before, the pool decided whether changeAsync's await found its change already published and
  whether a posted writer ever met a running one, so the floor flapped: CI run 43081575104 and the 2026-11-13 forced
  nightly both went red with every test passing. Behaviour is unchanged.
- test: DebouncedWork's and SupervisedWork's branch floors are 100 again on both platforms (AUTOMATION-1601). On SDK
  10.0.404 every await on a store change is a branch on whether the change had already published, and only a pool
  writer that won the race took that arm; new tests build each queue on a Store whose writer publishes inside the post
  and take every such arm. SupervisedWork's Close settles queued requests with `List.iter` instead of a task-CE `for`,
  dropping the enumerator null check no test could take. Behaviour is unchanged.

## 0.10.0-alpha.120 - 2026-11-17

- fix: a change batch re-checks the files after a saved file whose new declarations another check recorded first
  (AUTOMATION-1591). The batch compared the file's new signature with the last one any check had recorded, so when a
  scan in flight (its upstream table built before the save) or a plugin's live demand had already checked the saved
  bytes, the two were equal and nothing after the file was re-checked: the later files' answers, typed against the old
  declarations, stood. The batch now reads what the file declared before from a record of its EARLIER bytes only
  (`CheckCache.PriorDeclaration`); a record of the bytes on disk now says nothing about what the later files were
  typed against, so the batch re-checks them.

- feat: a warm daemon in a repository that asks for it goes quiet after a VCS operation until a client asks
  (AUTOMATION-1705). OFF by default: `.fshw.json` `"afterVcsOperation"` is `"checkUnasked"` (every batch checks as it
  arrives, as before) or `"waitForClient"` (what follows), decided per repository, with no environment override; any
  other value, a bool included, refuses the config. The trade, measured: waiting takes the runs a rebase starts
  unasked from 1 to 0; a check made after the daemon had settled, which answered in 24-40 ms from the run already
  made, then pays for that run itself (about 5 minutes for intelligence's full suite); a check made right after the
  rebase costs the same either way. intelligence will turn it on when it pins this alpha: its gates run on the
  server, where rebase-then-gate is the normal shape, and the run then happens inside the gate's heavy-run admission.
  FsHotWatch's own repository leaves it off. With it on, a rebase or checkout in a workspace whose daemon is running
  no longer starts checks and test runs (a full suite, in the incident) that nobody asked for. Each change batch is
  classified by the checkout's VCS position, read
  from files and never by running `jj`/`git`: for jj, the operation that last updated THIS workspace's working
  copy (`.jj/working_copy/checkout`), not the repository's op head, which every workspace moves; for git, `HEAD`
  and the commit its branch names (loose or packed). An edit checks at once, as before. The batch that arrives with
  a moved position is held and logged (`a VCS operation moved the tree (X -> Y); waiting for a client before
  checking what it rewrote`); a later operation joins it. A save after the operation is an edit and checks at once:
  each batch is compared with the position the previous one left. The next `Scan` request (`fshw check`) checks
  everything held, before the wait it grades after returns, so the first check answers for the tree the operation
  left; a check that arrives while the operation's batch is still debouncing gets one request carrying both, whose
  changes are admitted before the client wakes the gate (`VcsQuiet.decide`), the ordering fix for `waitForClient`.
  A jj move is an operation only when the operation WROTE files into the working copy, so a save is never held
  for an operation that did not make it: a move to `snapshot working copy` recorded edits already on disk, and one
  that wrote no file (`jj describe`, `jj commit`, `jj new` on `@`, importing a git commit) leaves the next save an
  edit that anchors the gate where the operation left it. Whether it wrote is read from
  `.jj/working_copy/tree_state`: a file recorded with an mtime at or after the operation's start (its metadata's
  `start_time`) was written by it. The tree id there was rejected: every jj command first snapshots the agent's own
  saves into it, so it moves under `jj describe` too. Field numbers are pinned by a test against a real jj 0.47.1
  repository. A position that cannot be read, a tree state that does not parse included, checks the batch.
  `GetDiagnostics` carries the gate as `vcs` (`{"state":"checking"}`, or `"waiting"` with `before`, `after` and
  `held`), and so does each session of a repository host's `ListSessions`, so `status` and `status --repository` can
  say a waiting daemon is not a hung one. Known limits, each pinned by a test: an operation slower than the debounce
  window can have its first part checked as an edit, since a VCS writes its position after the files; a jj
  operation that only deleted files reads as one that wrote none, so its batch checks; in a colocated jj+git checkout
  the jj position is read, and a git command moves it only when the next jj command imports it, so a `git checkout`
  checks as an edit. Each limit fails toward checking, never toward holding. In a repository that checks unasked, a
  check that arrives while a batch is still debouncing was already answered with that batch (the batch is owned work
  the check waits for), and a test now pins it; the `Scan` request's wake only spares that check the rest of the
  debounce window. `VcsPosition` (the detectors) and `VcsQuiet` (the gate, `AfterVcsOperation` and `Notice`)
  are new. BREAKING: `DaemonOptions` gains `AfterVcsOperation` (default `CheckUnasked`) and `VcsProbe` (default
  `VcsPosition.probeFor`), the seam a test moves the position through, and `DaemonRpcConfig` gains `GetVcs`.

- feat: a daily test-row log that outlives the outcome store's keys (AUTOMATION-1744). Each run's per-test rows
  are also written to a file of their own, `<store root>/test-rows/<yyyy-mm-dd>.<run>.<project>.jsonl.gz`: the run's
  recorded UTC day, its run id (or `sha-` and 12 hex of its hash when it is not letters and digits only), and 12 hex of
  its project's hash, since one run id covers every project a launch ran. It is written at the moment and from the
  same value its `<record id>.tests.jsonl.gz` index is filed, so the two carry the same rows, and written once, as a
  record is: a file already under its name is taken as filed. Each line names its run (key, project, run id, tree,
  tool, machine, instant) beside the row (name, outcome, ms), schema `fshw-test-rows-log-v1`, written by the index's
  own encoder. Its own retention, applied by the store's GC by whole files and the day in their name: past the TTL
  first, then the oldest days' files beyond the cap; a file not named as a run's is never deleted or counted.
  Defaults 90 days and 512 MiB, set by `"testRowsLog": { "ttlDays": N, "maxMegabytes": N }` in `.fshw.json` (each
  a positive whole number; a bad value refuses the config, and a store whose retention cannot be read deletes no
  file). `TestRowsLog.read` reads the log without changing it, each file on its own: one that is torn, not gzip or
  cannot be opened loses only its own run and is counted. BREAKING: `OutcomeStore.Store` takes the log's retention
  as a second argument (`Store(settings)` keeps the defaults), and `openFor` reads it from the repository's
  `.fshw.json`.

- feat: the outcome store keeps per-test rows (AUTOMATION-1744). A test run's rows (each test's name, outcome and
  duration, under the run's key, project, run id, tree, tool, machine and instant, written once per file) are filed
  beside its record as `<record id>.tests.jsonl.gz`, gzipped JSON lines, so a per-test flake rate outlives the
  checkout's `.fshw/test-runs`. They live and die with their record: GC evicts them with the key, counts their bytes
  toward the byte budget and deletes them with a superseded record it trims; a supersede drops them with the records
  it drops. No record read sees them (records are `*.json`). The outcome is a closed `TestRows.Outcome` that keeps
  `TimedOut` and `Cancelled` apart from `Failed`. BREAKING for an `IOutcomeStore` implementer: it gains
  `FileTestRows`, which files the rows of a just-computed record only. `OutcomeStore.readAllTestRows` reads every
  index without changing the store, counting a file that is not one.

- fix: a runtime setting in the environment fshw spawns from either never reaches the process it starts or moves the
  test-evidence key with its value (AUTOMATION-1749). The key read the daemon's own environment, while a repository
  host's children get their client's: a session's `DOTNET_ROLL_FORWARD` or GC setting reached its test hosts and never
  reached the key. Both now read one source, `ProcessHelper.inheritedEnvironment`. The key also reads the runtime's
  `COMPlus_*` spelling of its GC and JIT settings, which reached test hosts unkeyed. `TestEvidenceKey.keyedEnvironment`
  documents the decision for each class. A test-evidence key moves only where such a variable is set or a session's
  environment differs from the host's.

## 0.10.0-alpha.119 - 2026-11-16

- BREAKING: `PluginHost.EmitFileChanged` is internal. It broadcasts a change on disk to every plugin, and a consumer
  outside the library could re-fire plugins through it; a re-run of one plugin goes through `RerunPlugin`, which reaches
  that plugin alone (AUTOMATION-1739). A daemon-level test now runs the start step `fshw start` runs and asserts a
  bystander that subscribes to every file change is handed nothing.

- fix: `fshw audit --kind` refuses a kind it does not know instead of auditing it as a kind no store holds
  (AUTOMATION-1731). `--kind test,test-evidence` audited ONE kind named `test,test-evidence` and answered vacuous
  (exit 3), so a typo read as "nothing to compare". The kinds are now a closed `RecordAudit.RecordKind` parsed at the
  boundary (`AuditKind.parse`): the flag repeats, a comma list is split, `all` expands, and an unknown name is a usage
  error (exit 2) naming it beside the valid kinds. `Options.Kinds` is a `RecordKind list` and `AuditKind.find` takes a
  `RecordKind`; only a `--key` record, whose kind the store names, resolves by name (`AuditKind.ofStoredName`).

- fix: the options and test-evidence keys no longer read the host knobs (AUTOMATION-1725). Behaviour change: both keys
  move, so each workspace evaluates and tests cold once after this release. `SessionScope.hostKnobs` names, each with its
  reason, the variables that configure the host or the CLI around an evaluation and never what it produces:
  `MSBUILDDISABLENODEREUSE`, `DOTNET_CLI_USE_MSBUILD_SERVER`, `DOTNET_CLI_TELEMETRY_OPTOUT`, `DOTNET_NOLOGO`,
  `DOTNET_SKIP_FIRST_TIME_EXPERIENCE` and `MSBUILDTERMINALLOGGER`. fshw itself injects `MSBUILDDISABLENODEREUSE` into
  the dotnet children it starts, so keying it split one evaluation across start modes: the 11-15 audit's two options
  keys of one tree differed in that label alone. The options key also stops keying `SessionScope.processOwned` (written
  by the evaluating process from the SDK the `sdk` label already keys). A knob the evaluated files name is still
  keyed. `TestEvidenceKey.keyedEnvironment` is the test-evidence half, now testable on its own.

- fix: a prefixed environment variable in the options key is classified, and one no list classifies is keyed AND
  reported (AUTOMATION-1725). A variable under `DOTNET_`, `MSBUILD` or `NUGET_` that the evaluated files do not name is
  either `Evaluates` (keyed, with a reason), `DoesNotEvaluate` (not keyed, with a reason and the evidence), or
  unclassified: still keyed, so an unlisted variable can only cost a miss, never give a false hit, and now named in the
  daemon log (`options: keyed, unclassified: NAME`) and in the filed inputs (`unclassified`). A variable the files name
  is keyed whatever its class. `MSBUILDALWAYSOVERWRITEREADONLYFILES` (only in the build's Copy task) and
  `DOTNET_ENVIRONMENT` (in no SDK assembly) are no longer keyed; both were in every options key intelligence filed
  under alpha.150. Part of the same key change as AUTOMATION-1725's and AUTOMATION-1726's entries.
  `TestEvidenceKey.unclassifiedEnvironment` names the variables the test-evidence key reads by prefix alone.

- fix: a build beside an options evaluation no longer stops it being filed: the projects' build output is a replay
  precondition, not a key (AUTOMATION-1726, ADR-076). Behaviour change: the options key moves
  (`OptionsRecordSchema` `fshw-options-semantics-v2`, the index `fshw-options-inputs-v2`), so each workspace evaluates
  cold once after this release, in the same release as AUTOMATION-1725's key change. `FiledInputs.ofEvaluation` parses
  an evaluation's inputs once, against each project's `bin/` and `obj/<Configuration>/`: the compile items generated
  there become `Generated`, which a replay requires to exist (and evaluates without, which regenerates them) but whose
  bytes are not keyed, and probes of those directories are dropped; restore's outputs in `obj/` itself (the assets,
  the nuget.g props) and every listing stay keyed. The filer watches only what is keyed. Measured on intelligence, a
  record holds 64 generated items and 100 build-output probes; built against clean, every project kind (library, test,
  web SDK, Fable) evaluates to identical options. Keyed, a build writing them while discovery evaluated refused the
  filing (pin150-gate, e5-150, canary-fshotwatch-cli).

## 0.10.0-alpha.118 - 2026-11-16

- fix: a plugin re-run reaches that plugin alone, so a daemon's start no longer builds ahead of its own discovery
  (AUTOMATION-1726). `PluginHost.RerunPlugin` broadcast its synthetic `FileChanged` to every subscriber, relying on the
  others to answer from their task caches. At a start, ADR-074 re-runs each declared-input plugin with nothing on record;
  the build plugin, whose project graph was still empty, had nothing cached and ran `dotnet build` 0.3 s ahead of the
  options evaluation, which saw `bin/` and `obj/` move and filed no record (alpha.150, pin150-gate and e5-150). The
  re-fire now goes only to the named plugin, and a pattern with no plugin of that name is refused rather than answered
  `Ok`. A re-run no longer unsets any file's check, since nothing changed on disk. `RerunPlugin` takes a `PluginName`
  and resolves it to a `Rerun` (private: one registered plugin and the change it is re-fired with), the only value the
  one-plugin dispatch accepts, so a re-run aimed at no plugin or at every plugin cannot be written.
  Measured on intelligence (thellma-and-louisa), the stray build ran 64.0–71.5 s from the daemon's first 0.1 s, over an
  empty graph (its artifact freshness and copy checks examined nothing): e5-150 (alpha.150) 64.0 s, 23 of 25 projects;
  canary-fshotwatch-cli (alpha.150) 67.6 s, 23 of 25; land (alpha.150) 71.5 s, 7 of 25. It did not delay the first
  check (the scan waits for a build the tree owes in any case, and this one started before discovery); what it cost is
  the record: e5-150 and canary filed none (evaluations of 23.7 s and 19.6 s, a retry included), so their next start
  evaluated again (e5-150: 10 s) instead of replaying (0.8 s on land). With the fix, a start whose tree owes a build
  runs it after discovery, as a cold scan does: up to the evaluation's length later on a start with no record.

- fix: options-inputs and portable options records write every set in one canonical order (AUTOMATION-1723,
  AUTOMATION-1672). What an evaluation read, probed and listed, and the variables its files name, are gathered in
  concurrent collections whose order is the process's hash order, so two evaluations of the same inputs filed different
  bytes. `OptionsRecords.Canonical` sorts paths and listings ordinally and names each variable once, in its ordinally
  first spelling (MSBuild names are case-insensitive); the records' serialisers and `OptionsInputs.list` apply it. Keys
  are unchanged: `optionsKey` sorts its labels and each listing's entries already. `OptionsCanonicalOrderTests` shuffles
  and repeats every set and holds the bytes, their digest and the key fixed.

- feat: a tree's file hashes can be read through a stat-validated cache (AUTOMATION-1696, E5).
  `TreeHash.Hashing = FullRehash | StatValidated of cacheFile` and `TreeHash.ofWalkedWith`; `ofWalked` and
  `Lookup.ofRepo` keep the full re-read, the mode for the nightly audit and the verdict before a land or a release.
  `ContentHashCache` remembers each file's hash in `.fshw/content-hash-cache` with its identity (`FileIdentity`: size,
  mtime and ctime in nanoseconds, inode, device; getattrlist on macOS, statx on Linux) and trusts it only while that
  identity is unchanged and the file last changed more than two seconds before its read began (git's racy rule);
  anything else is read again and reported untrusted with why. `fshw-lookup --cached` uses it: on intelligence (AOT,
  laptop) a warm lookup takes 69 ms against 172 ms for the full re-read, the tree hash the same.

- perf: `.gitignore` rules are compiled once per process and skipped for a path that cannot match them
  (AUTOMATION-1696, E5). On intelligence `TreeHash.compute` (JIT, the daemon path every check takes) drops
  1,121 → 234 ms, the hash unchanged. New `PathFilter.IgnoreRules`, which `GitIgnores` now uses: the same `Ignore.IgnoreRule` per
  line and the same last-match-wins answer, with each rule compiled once (`Ignore` builds a `RegexOptions.Compiled`
  regex per rule for every matcher, so every `GitIgnores` paid a JIT compile per rule) and a rule skipped for an
  ASCII path lacking a literal every match of it contains. Lines with classes, escapes or text `Ignore` leaves
  unescaped, and paths with a non-ASCII character, always run the regex. Also on intelligence (JIT): resolving the
  declared directories 300 → 21 ms, the tree walk 370 → 73 ms.
  `GitIgnoreEquivalenceTests` checks the answers file by file against `Ignore` as the oracle, over generated rule
  sets and generated trees with nested `.gitignore` files.

## 0.10.0-alpha.117 - 2026-11-14

- fix: a directory removed after its parent listed it, before the walk read it, is absent, not a hole
  (AUTOMATION-1721). `SafeWalk` reported it as "could not be read (Could not find a part of the path …)", so any walk
  racing a directory's deletion came back incomplete: the pin test over `tests/` failed a good run while
  TraceFixtures removed its `bin-scratch/<guid>` scratch, and a tree hash taken during such a cleanup was unhashable.
  This is the rule a missing walk root already followed (`unreachable`). A directory that still exists but cannot be
  read, or that reads as missing only because its parent cannot be traversed, stays a hole.
  Behaviour change: when a directory vanishes mid-walk, the tree hash (`TreeHash`, the receipt input tree) is now
  COMPUTED, without that directory's contents, where it used to be `None` (no hash, the tree unreadable). A hash now
  exists in that case. It is no less sound than before: any edit concurrent with a walk already yields a mixed
  snapshot, and the next read of the tree hashes what is there.

- fix: a pattern plugin's declared inputs are matched by the daemon's own case-insensitive `FilePattern.matches`,
  never by the OS glob (AUTOMATION-1577, ADR-074). The glob is case-sensitive on Linux, so a file such as `X.FSX`
  would have been left out of the `*.fsx` key while the watcher reacts to it: a change to it would not have moved
  the key, and an older outcome would have answered. `PluginInputs.matches` enumerates every file in the watcher's
  scope and filters with `FilePattern.matches`; a test pins it.

- feat: the record audit reports LOOKUP AGREEMENT when given shadow logs (AUTOMATION-1577, ADR-074 night count (b)).
  `RecordAudit.Options.ShadowLogs` / `Request.ShadowLogs`; `Report.Agreement : LookupAgreement = NotAsked | Tallied of
  AgreementTally` (publications, daemon greens, the lookup greens among them, lookup greens on daemon reds); a lookup
  green on a red makes the audit a mismatch, and 0% agreement or no daemon green makes it vacuous. `render` prints the
  rate and `LOOKUP AGREEMENT 0%` / `LOOKUP GREEN ON RED`; the JSON carries `lookupAgreement` with an `alarm`. `RecordAudit.agreementAlarm` is the one place
  the verdict and the text read the alarm from. `Report.RecordsVerdict`
  (JSON `recordsVerdict`, and the `records:` line) is the record comparison alone, ADR-074's night count (a), so an
  agreement alarm never reads as a records verdict.

- feat: a plugin that declares its own inputs is answered by its last outcome while they are unchanged
  (AUTOMATION-1577, ADR-074). New module `PluginInputs`: `LookupEligibility = DeclaredInputs of first: InputSpec *
  rest: InputSpec list | NoDeclaredInputs of reason`, `InputSpec.Matching of FilePattern * entry` (a file command's
  pattern, and the digest of its own configuration entry, `entryDigest`), `matches` (the files the pattern declares:
  its watcher's scope, `ScopeExcludedDirs`), `digest` (each match's content, each unreadable directory as a hole,
  the entry and the toolchain) and `key` (kind `plugin-inputs`). `Watcher.kernelExcludedDirs` is internal, not
  private.

## 0.10.0-alpha.116 - 2026-11-14

- fix: `PluginActivity.State` no longer spins forever when live recordings hold the bytes over the 2 MB activity cap
  and no history is left to evict (AUTOMATION-1703). Live and history bytes are counted apart: a live recording's
  log is bounded by its own share (`maxTotalBytes / 8`) and drops its oldest lines past it, and history is evicted
  oldest-committed first only while it exceeds what live recordings leave of the cap. History is now one list across
  plugins in commit order, so the cap evicts by commit order where it used to evict by `StartedAt`.
- **BREAKING (API):** `RunRecord` gains `ActivityTrim: ActivityTrim` (`Untrimmed | Trimmed of droppedLines`), the
  lines the cap dropped from the run's log. The IPC `lastRun` object carries it as `activityDropped`, present only
  when lines were dropped.

- refactor: the outcome store (`OutcomeStore`, its disk backend of `IOutcomeStore`) and the repository identity that
  names its directory (`RepositoryIdentity`, `RepoIdentity`, `StoredName`, `MacAttrList`) move into `FsHotWatch.Core.dll`
  under their own module names (AUTOMATION-1695). The store's directory is unchanged: `RepoIdentity` takes Core's
  `ContentHash.ofText`, the same SHA-256 as `CheckCache.sha256Hex`. `IdentityError.InvalidPath`'s message quotes the path
  with `%s`, not `%A` (Core compiles with `--reflectionfree`).

- refactor: the tree walk and hash move into `FsHotWatch.Core.dll` under their own module names (AUTOMATION-1695,
  experiment E5): `TreeHash`, `VerdictInputs`, `ConfiguredTestRoots`, `Discovery`, `PathFilter`, `SafeWalk`, `FsHwPaths`,
  `ContentHash`, `Json`, `Logging` and `Locking`. No caller changes. Core now references `Ignore`, its one dependency besides
  FSharp.Core, which this package declares for it.

- fix: a record a deterministic action has just COMPUTED moves the unreadable or foreign files under its key into
  quarantine, by rename, and the key answers again (AUTOMATION-1701, ADR-072). Before, one unreadable file left its
  key a miss for as long as it stayed. New: `IOutcomeStore.FileComputed` taking `OutcomeRecords.Computed`
  (`OutcomeStore.justRan`, `Through.fileComputed`), `SiblingPolicy` (from `Ran`: `NonTest` quarantines, `TestRun` and
  `InRun` keep), `QuarantineReason`. Reads and plain `File` move nothing unreadable (AUTOMATION-1568); test keys keep
  1568 exactly. Every quarantine leaves a note in `quarantine-why/`; `readQuarantine` and `fshw audit`
  (`quarantined`, `quarantinedUnnoted`) report them by kind, key and when. `InMemoryOutcomeStore.Quarantined` carries a
  `QuarantineReason`.

- feat: `OutcomeStore.Collect`, `collectDue`, `collectNothing` and `Wired` (a store with the collection the code
  that opened it hands over), plus `Through.tryHistory` (tells an unreadable key from an empty one, AUTOMATION-1615)
  and `Through.supersede` (AUTOMATION-1695). `ShadowVerdict.Collect` is now an abbreviation of `OutcomeStore.Collect`.

- feat: `OutcomeStore.Through` (`file`, `lookup`, `lookupWithOutputs`) reads and files a `Record` through any
  `OutcomeRecords.IOutcomeStore`; `TestFailureClearance.lookupForCheck` takes one
  (AUTOMATION-1695); the disk store is one. `InMemoryOutcomeStore` gains `Keys`, `TextOf`
  and `Replace`.

- refactor: L1, the outcome store's records, moves into `FsHotWatch.Core` as `OutcomeRecords` (AUTOMATION-1695).
  It contains the record codec (`RecordCodec`, unchanged byte for byte, which `RecordBytesGoldenTests` pins), `StoredRecord`,
  whose counts, duration and run id live in `Ran` (`TestRun | InRun | NonTest`) and nowhere else, and one read
  of a key as a union (`KeyRead`: `NothingFiled | OnlyRejected | Answered | Unreadable`). It also has the store interface
  `IOutcomeStore` and an in-memory store for the simulation. `OutcomeStore.Store` implements `IOutcomeStore` and
  reads through `KeyRead.ofFiles`; its existing members are unchanged. `OutcomeStore.Counts` is an abbreviation of
  `OutcomeRecords.Counts`. A payload with a duration and no counts, which no writer files, now reads as torn.

- refactor: R(c, T), the requirement set a lookup verdict is decided over, moves into `FsHotWatch.Core` as module
  `Requirements` (AUTOMATION-1695): `Configured`, `Command` (Check | Confirm), `Subject` (tree, producer, K_P keys),
  the key functions and `requirements`. The keys and requirements are unchanged.

- refactor: `ActionKey` and `LookupVerdict` (with the record outcome `Pass | Fail`) move into `FsHotWatch.Core.dll`, which
  this package carries, under the same module names (AUTOMATION-1695, re-architecture Phase 1: the correctness core
  into a project with no FCS reference). `OutcomeStore.Outcome` is now an abbreviation of `LookupVerdict.Outcome`, so
  every `OutcomeStore.Outcome.Pass` / `.Fail` still compiles. Source-compatible. A project that references FsHotWatch
  by project reference must also reference FsHotWatch.Core, as every project in this repository now does. Two
  details changed: `ActionKey.KeyValue` is a reference type rather than a struct (a struct read across the assembly
  boundary copies on every `.Text`, FS0052), and the empty-or-multiline kind error quotes the kind with `%s`, not
  `%A` (Core compiles with `--reflectionfree`).

- build: the FsHotWatch package carries `FsHotWatch.Core.dll` in `lib/` (AUTOMATION-1695). Core is still not a
  package of its own (AUTOMATION-1668); this package now references it, because the re-architecture moves the
  correctness core (L0-L2) into it. FsHotWatch.Analyzers no longer packs its own copy, so the assembly ships once.

## 0.10.0-alpha.115 - 2026-11-14

- feat: the clean-recompute audit reports a kind that compared nothing as a finding of its own, not only through exit
  3 (AUTOMATION-1684). `RecordAudit.KindTally.finding` is `KindFinding.Compared | Vacuous of why` (the clean store
  holds no key of the kind; the audited store holds none of its clean keys; no shared key holds a readable record).
  `render` prints such a kind as `<kind> VACUOUS: clean keys N, shared M, nothing compared (<why>)` where it printed a
  line indistinguishable from a clean kind's, and the `fshw-audit-v1` JSON gives every kind `vacuous` (with
  `vacuousReason` when true) and lists them in a top-level `vacuousKinds`. The verdict and exit code are unchanged.

- feat: preprocessors are offered only the repository's own files (AUTOMATION-1680 follow-up). New module
  `RepoFiles`: `RepoFile` is a file under the repository root with every symbolic link resolved, not ignored by the
  checkout's `.gitignore` files, and not build output (`obj/`, `bin/`); `parseAll` drops everything else and
  `parseWith` names why (`Excluded.OutsideRoot` | `Ignored` | `BuildOutput`). `PluginHost.RunPreprocessorsFor` parses
  each batch once, at its boundary, so a package's `_content` source in the shared NuGet cache, a file behind a link
  out of the tree (`.devenv` into the nix store), an ignored file or build output never reaches a preprocessor. New
  `PathFilter.realPath` and `PathFilter.resolvesOutsideRepo`. Breaking: `IFsHotWatchPreprocessor.Process` takes
  `RepoFiles.RepoFile list` instead of `string list` (`RepoFiles.path` gives a file's path as the batch spelled it).

- feat: AUTO idle exit follows what a restart would select (AUTOMATION-1623, ADR-069). A `/.workspaces/` checkout
  with no `idleExitMin` now exits after 5 minutes idle when a restarted daemon's first check would select its tests
  correctly, and keeps 30 when it would run the full suite. Measured on intelligence: where a restart selects
  correctly, fresh and resident daemons answered a 14,730-test edit in 372 s and 368-369 s, while the resident one
  held 9-11.5 GB idle; a test-less edit costs +58 s after an exit. New module `Restart`: `Restart.Selection`
  (`SelectsCorrectly tree` | `WouldRunFullSuite reason`), `publish`, `read` and `pathOf` (`.fshw/restart-selection`;
  absent or unreadable reads as `WouldRunFullSuite`). New `IdleExit.IdleWindow` (`Fixed` | `AutoByRestartSelection`),
  `autoWindowFor` and `AutoRestartSelectsMin`. The default checkout stays exempt, and an explicit `idleExitMin` or
  `FSHW_IDLE_EXIT_MIN` is `Fixed` and ignores the selection; the pressure floor still applies. Breaking:
  `resolveThreshold`, `ResolvedIdleExit.ThresholdMin` and `DaemonOptions.IdleExitMin` are `IdleWindow option`;
  `IdleExitDeps.BaseThresholdMin` is replaced by `Window` and `RestartSelection`.

- BREAKING: a scan that has to rewrite a file now FAILS the check, instead of grading the rewritten tree (AUTOMATION-1680,
  ADR-068). `check` and `confirm` force a scan before they grade, and the scan ran the format-on-save formatter
  (`"format": true`). It rewrote an unformatted file in place and reported "rewrote 1 of N" as a pass, so the check
  certified the rewritten working copy while the commit kept the old bytes. CI's `dotnet fantomas --check` went red on
  main three times over trees `check` had passed. Now a rewrite during a scan fails that preprocessor's status, which
  names each file: "these files were rewritten: …; include them in the change and run the check again". `check` prints
  that and `verdict.json` records it. The failure stands through later change batches (the rewrite's own watcher echo,
  whose "rewrote 0 of 1" used to replace the scan's status, among them) until a scan rewrites nothing. The next check
  is then green over the rewritten tree. Applies to every preprocessor, configured generators included. A save's
  change batch and `fshw format` still rewrite as asked. Measured on a large consumer: about 1% of checks rewrite a
  file, so about 1 check in 100 needs a second run. New `PluginHost.PreprocessPass` (`Apply` / `Judge`),
  `PluginHost.RunPreprocessorsFor` and `PluginHost.JudgePreprocessors`; `RunPreprocessors` is unchanged (`Apply`).

## 0.10.0-alpha.114 - 2026-11-14

- feat: a stopping daemon logs one line naming what stopped it, ahead of "Daemon stopped." (AUTOMATION-1675). The
  log used to read the same for every stop, so nobody could tell who stopped a measurement daemon three times in one
  afternoon. New module `DaemonStop`: `StopCause` names each way a daemon ends: a stop RPC (`Shutdown` or
  `ReleaseIfSole`, with the calling CLI's command line, pid and cwd), a signal, a `.fshw.json` change, idle exit, a
  vanished root, a wedge, an in-process `RequestShutdown`, or a run cancelled with no recorded cause. The first cause
  asked for is kept (`Daemon.Stop`, `Daemon.StopCause`) and logged as `stop cause: …`. New `IpcClient.shutdownAs` and
  `releaseIfSoleAs` send the caller's `StopClient`; a daemon from before this release has no overload taking one, and
  the client asks it again without. `IpcClient.shutdown` and `releaseIfSole` are unchanged, and an older CLI's bare
  call still stops the daemon, logged as a client that did not describe itself. `DaemonRpcConfig` gains
  `RequestStop`, which the stop RPCs call with the `RpcStopRequest`; `RequestShutdown` is unchanged. Code that
  constructs a `DaemonRpcConfig` must set the new field.

- fix: a native FSEvents stream keeps draining fseventsd while the daemon is busy (AUTOMATION-1543). The stream's
  callback used to run the change handler on the CFRunLoop thread: read and hash the file, then wait up to the
  store's 5 s admission bound for the daemon to accept the change, slowest exactly while a build or FCS is busy.
  fseventsd holds every event queued for a client until its callback returns, so its memory grew with the gate's
  events for as long as the daemon was slow. The callback now only posts to an `EventDrain`, a deduplicated
  in-process queue with its own handler thread: the backlog waits in-process, bounded by distinct paths rather than
  by events, and a path that changes again while the handler reads it is delivered again. `FsEventStream.DrainStats`
  reports what the callback took and what the handler ran.

- refactor: `DispatchBatch.Current` is a `DispatchBatchScope` (`Outside | InBatch of DispatchBatchId`), not an
  `int64` with 0 for "outside a batch" (AUTOMATION-1635). A key function that shares a batch's work matches
  `InBatch` and so cannot compare an id when there is no batch. `DispatchBatchId` is made only by the framework.
  **Breaking** for a plugin that read `Current` as a number.

- fix: a line added above a test no longer changes its file's API signature (AUTOMATION-1664). xUnit v3's `Fact` and
  `Theory` also take `[<CallerLineNumber>]`, so the test's line was in the signature, and any edit that moved a test
  re-keyed every later file of its project (in a large repository, 619 of 638 files of the biggest test project carry a
  test, so an edit there re-keyed about half that project). The signature names positions nowhere else. An argument the
  compiler fills from the call site (`[<CallerFilePath>]`, `[<CallerLineNumber>]`, `[<CallerMemberName>]`) is now
  rendered as `<caller>`; which ones are is read from the declaring assembly's metadata, since FCS reports no
  caller-info attribute on a constructor parameter (an attribute type declared in the checked project has no metadata
  on disk and is rendered as before). **One-time re-key:** `CheckRecordSchema` is now `fshw-check-semantics-v7`.

- fix: a file's API signature names a path inside the checkout relative to its root, so a test file has one signature
  in every checkout (AUTOMATION-1664). xUnit v3's `FactAttribute` and `TheoryAttribute` take `[<CallerFilePath>]`,
  which FCS fills in with the file's absolute path, and `FSharpAttribute.Format` rendered it into the signature: each
  checkout gave a `[<Fact>]` file its own signature, and since an earlier file's signature is part of every later
  file's key, test-file keys were shared across two checkouts of one tree only 62 of 1584 times (4%; `src/` 96%).
  `ApiSignature.signatureText` now renders with the root replaced by `${repo}` wherever it stands as a whole path
  prefix (`PathToken.tokenize`, the rule portable records use), after making any virtual path real; it and `ofResult` take the
  repository root. **One-time re-key:** `CheckRecordSchema` is now `fshw-check-semantics-v6`, since a record filed
  before it carries the checkout's signature under a key that does not name the checkout.

- fix: **one-time re-key** for the `#nowarn` fix above (AUTOMATION-1664): `CheckRecordSchema` is now
  `fshw-check-semantics-v5` (AUTOMATION-1613 took v4). A record an earlier fshw filed may carry a diagnostic its file `#nowarn`s, a FAIL outcome
  and signatures computed from it; under v5 none of them is replayed, so the first check under this release replays
  nothing, and every test-evidence K_P (which folds the checker build) moves with it. The record-key goldens are updated.

- fix: a live check that reports a code its own file `#nowarn`s is re-checked on a fresh checker (AUTOMATION-1664).
  Such an answer comes from a warm TransparentCompiler that misread the file after a referenced assembly's stamp
  moved, and nothing else it said about the file is trusted either. `CheckPipeline` now detects it
  (`FcsDiagnosticFilter.nowarnFaultCodes`: a warning, or one the flags promote, whose code the file's own `#nowarn`
  names), logs `FCS FAULT in <project>: the check of <file> reported FS<code>…` at warn level, and checks the file again
  on a checker built for that one answer (`CheckPipeline(freshChecker = …)`); a fresh answer that still names such a
  code is logged too and kept. A cold check of a healthy tree never trips it: 0 of 3511 check records in a clean store
  of a large repository name a code their file `#nowarn`s.

- fix: a `check` record no longer files a diagnostic the checked file's own `#nowarn` silences (AUTOMATION-1664). A
  long-lived TransparentCompiler checker that has seen a referenced assembly's stamp move reports, from then on, a
  warning the file `#nowarn`s, and `--warnaserror` makes it an error; a fresh checker of the same inputs reports
  nothing. The record filed it raw, so one warm re-check put a FAIL under a key whose clean recompute passes (seen as
  FS3536 and FS1182 in ten records). `CheckOutputs.ofResult` now files `FileCheckResult.ownDiagnostics`: the raw set
  less what the file's `#nowarn` silences under its own flags (`FcsSuppression`, without the host's configured codes,
  which the key does not name). The outcome, `CheckCache.fcsCheckSignature` and the API signature's error gate
  (`ApiSignature.ofResult`, which replaces `ofCheck`) are computed from that set too, so a live check and its replay
  agree. Both signature functions now take the `FileCheckResult`.

- feat: the clean-recompute audit compares every record kind with a comparison of its own (AUTOMATION-1633). Outputs
  are compared with each producer's checkout root as a token (`PathToken.tokenize`, the AUTOMATION-1602 (b) rule), so a record filed in another
  checkout is not a difference. `options-inputs` compares its read, probe, listing and environment-name sets as sets;
  `test` its outcome and counts, not its duration; `test-evidence`, read from the evidence store beside the outcome
  store, its project, counts and each test's name and status, not its producer, durations, report id or coverage.
  `AuditKind.all` lists every kind a clean recompute files.

- feat: `RecordAudit`, the clean-recompute audit (ADR-059 §35 Change 1a, AUTOMATION-1633): for every key a clean
  store and an audited store both hold, every stored record must equal the clean one (check records field by field:
  outcome, diagnostics as a multiset, FCS, used and API signatures; any other kind by outcome and outputs digest).
  Seeded, deterministic sampling per kind; a kind list open to new kinds (`AuditKind.find`). `OutcomeStore` gains two
  pure reads that quarantine nothing: `readAllWithOutputs` and `readKeyAt`.

- feat: options records that replay across checkouts, in SHADOW only (AUTOMATION-1602 (b)). Behind
  `optionsRecordsPortable: "shadow"` (with `optionsRecords`), each filed evaluation is filed a second time
  with the checkout root as the token `${repo}` (`PathToken`), under two new record kinds
  (`options-portable-inputs`, `options-portable`) whose keys name no root: files under the root are keyed
  by their bytes with the root tokenized (so `project.assets.json` is the same in every checkout), and
  generated compile items by the bytes filed with them (so a fresh checkout that has not written them yet
  still matches). Before an evaluation the root-keyed lookup missed, the portable lookup runs; the
  evaluation runs anyway, and one line of `<store>/../shadow/options-portable.jsonl` records whether the
  portable key matched, which inputs moved, and every field where the filed options differ from the
  evaluated ones. Nothing is served from a portable record. The existing kinds and keys are untouched, so
  this re-keys nothing. A root reached through a symlink or spelled in another case, an option naming a
  temporary directory, a value the root survives tokenizing in, and a path into a nested checkout are
  never filed portably.

- fix: a configured test project outside the discovery roots is hashed, and never carried as covered
  (AUTOMATION-1617). A `tests.projects` entry under `bench/` was in no tree hash, so an edit to it, or to a project it
  references, left a green earned before the edit applying; and a first whole run of it counted as whole-project
  coverage for the rest of the model generation, though nothing re-selects it. The tree hash now walks, beside `src/`
  and `tests/`, the directory of every configured test project and of every project in its `ProjectReference`
  closure that lies outside them (`ConfiguredTestRoots.locate`, by `--project` path or by `<project>.fsproj` under the
  roots); one that cannot be located is an entry of the hash by name, and the coverage description names it
  (`Walked.Unlocated`, `Coverage.Unlocated`). `EarnedEvidence.fromCompletion` vouches for such a project when it ran
  whole in that completion, but never records it as covered, so `wholeProjectGap` owes it a whole run on every launch.
  **`TreeHash.Algorithm` is now `fshw-tree-sha256-v5`: what is hashed changed, so every verdict written under v4 stops
  applying once.**

- fix: a check-record key no longer names a sibling directory whose name starts with the checkout root's by the
  root's placeholder (AUTOMATION-1640). `CheckCache.relativizeOption` replaced the bare root anywhere in a compiler
  option, so under the root `/w/e2a` the sibling `/w/e2a-old/x.dll` became `${repo}-old/x.dll`, which `/v/e2a-old/x.dll`
  under `/v/e2a` (or `/w/e2-old/x.dll` under `/w/e2`) also became: different files, one options hash, one key, and a
  record replayable for inputs it was not filed for. `OutputIdentity.normalizeResource` did the same inside an F#
  resource. Both now replace the root only at a path boundary: followed by a directory separator or the end of the
  string (for a resource, the end of the data or of the pickled string). A path under the root, and the root itself,
  still relativize exactly as before, so replay across checkouts is unchanged; a root given with a trailing separator
  now also relativizes a bare occurrence of itself. **One-time re-key:** `CheckRecordSchema` is now
  `fshw-check-semantics-v3` (AUTOMATION-1656 took v2) and `OutputIdentity.Schema` `pe-v3`, so the first check under this release replays nothing,
  and every test-evidence K_P (which folds the checker build) moves with it.

- perf: `OutcomeStore.Store.GcIfDue(now, keep, interval)` runs `Gc` only when none completed within the interval
  (AUTOMATION-1665). A GC reads every record in the box-wide store, so it costs O(store), not O(run): 110 s of a 125 s
  post-run tail on a laptop store. The time a GC completed is written to `gc-stamp` in the store root; a missing or
  unreadable stamp means none has. It returns `GcRun.Ran evicted` or `GcRun.NotDue lastRanAt`. `defaultGcInterval` is
  6 h, against a 14-day TTL, so eviction can be up to 6 h later than before. `Gc` itself is unchanged.

- fix: a project's `--reflectionfree` no longer leaks into the checks of other projects (AUTOMATION-1656). FCS builds
  `TcGlobals` once per framework-imports key (framework references, language version, nullness) from the options of
  whichever project it bootstrapped first, and shares it with every other project on those references. A test project
  referencing a `--reflectionfree` library was then checked as if it set the flag, and `sprintf "%A"` was reported as an
  error real fsc accepts; the reverse hid the error from the project that sets it. Projects whose `TcGlobals` options
  (`--reflectionfree`, `--realsig`, `--quotations-debug`, `--pathmap`, `--nodebugdata`, `--compiling-fslib`;
  `CheckerPartitions.globalsOptions`) differ from the first project's now check through a sibling checker of the same
  configuration (`CheckerPartitions.adopt`/`forOptions`). A repository whose projects agree on them keeps one checker.
  `CheckRecordSchema` is now `fshw-check-semantics-v2`, so check records filed with the leaked flag are not replayed.
  Still open, upstream: inside one project's check FCS types the projects it references under that project's
  `TcGlobals`, so a `--reflectionfree` project referencing one that uses `%A` sees that value typed `obj`.

- feat: a check-record or plugin task-cache miss says why (AUTOMATION-1607). Each check-record miss logs one debug line
  naming the key component that moved since the last record filed for that file (`key moved: toolchain`, `options`,
  `content`, `upstream`, `project-outputs`), or the earlier file it was keyed provisionally behind (`behind
  src/Lib/A.fs`), or `no earlier record remembered` (never filed, or filed before this side index existed).
  Every scan then logs one summary line per project, e.g. `check records miss: Tests.Unit.fsproj: 637 missed —
  636 behind tests/Shared/Scrub.fs; 1 key moved: upstream`, and one per plugin for task-cache misses, e.g. `task cache
  miss: analyzers: 2780 missed — 2780 inputs moved: analyzer-inputs`. The last key's inputs are kept in a side index
  beside the outcome store (`last-keys/check/`), one small file per (project, file), read once per miss; no scan of the
  store. Diagnostics only: no key, record schema or served answer changes.

- perf: adding or removing a Compile item no longer re-keys every check in its project (AUTOMATION-1613). The options
  hash a check key folded in named the whole source list, so one new file moved the key of every file in the project.
  A check reads of that list only the files before it, which its upstream chain already names by path and content (or
  signature), and whether it is the last compiland (an application's last file may omit its module declaration,
  FS0222). Keys now name `getProjectFlagsHashRelativeTo` (the options without the source list) and a per-file position
  term from `compilePositions`: `last`, `followed`, or, for a file listed twice or followed by a missing or non-F#
  file, the whole list as before. The signature chain (`apiUpstreamFingerprintsWith`) and the check-record chain start
  from the same flags hash. So a file appended to a project re-keys only the previous last file, and one inserted in
  the middle only the files after it; projects that reference it still re-key, as they can see what it declares. New:
  `CheckCache.getProjectFlagsHashRelativeTo`, `compilePositions`, `keyedOptionsTable`, `keyedOptionsIn`, `keyedOptionsOf`,
  `UpstreamFingerprints.KeyedOptions`. **One-time re-key:** `CheckRecordSchema` is now `fshw-check-semantics-v4`, its own
  bump (AUTOMATION-1656 took v2, AUTOMATION-1640 v3), so the first check under this release replays nothing, and every
  test-evidence K_P moves with it. It rides the batched re-key release (AUTOMATION-1632).

## 0.10.0-alpha.113 - 2026-11-13

- fix: a wait takes one reading of its clock per sample (AUTOMATION-1646). `waitForAllTerminal`'s loop read its clock
  three times a tick (the wedge sample, the deadline, the log cadence), so a clock moved between them was seen by the
  deadline and log reads but not by the wedge sample. Declared work outlasting the stall threshold could then be charged
  as silence the moment it ended, and the fold after it named WEDGED at once. In production the gap is microseconds; in
  tests driven by `ManualClock`, whose `AwaitSamples` counts two reads as one whole sample, it reddened `the fold after
  a declaration longer than the stall threshold is not instantly wedged` under gate load.
- fix: a task-cache miss reason no longer depends on unrelated work (AUTOMATION-1647). The process-wide key-fingerprint
  registry behind miss reasons (`TaskCache.KeyFingerprints`) is bounded at 8192 and used to drop every entry when it
  filled, so a key minted before some other work crossed the bound lost its fingerprint and its miss reason degraded from
  `InputsChanged [...]` to `InputsNotComparable`. It now evicts the least-recently-used entry one at a time, and a read
  counts as a use. Only the reason was ever affected: whether a lookup hits is key equality, unchanged.

## 0.10.0-alpha.112 - 2026-11-12

- fix: the daemon evaluates projects only with an SDK whose MSBuild its own runtime can host (AUTOMATION-1621). With no
  `global.json`, `dotnet` resolves the newest installed SDK; once a .NET 11 SDK is installed (GitHub's ubuntu-26.04 image
  20261111.196 ships 11.0.100), a .NET 10 daemon loaded its MSBuild and every evaluation failed with "Could not load file
  or assembly 'System.Runtime, Version=11.0.0.0'", so no project loaded. New `SdkChoice`: the SDK `dotnet` resolves is
  still used whenever this runtime can host it, so a `global.json` and its rollForward still decide. A newer major that
  no `global.json` asked for is replaced by the newest installed SDK this runtime can host, and logged. A `global.json`
  that selects a newer major is refused, never overridden, naming both versions and the file. No record key changes and
  no schema constant moves: an options record is already keyed by the MSBuild path it was evaluated from (`Sdk`), which
  names the chosen SDK, so a different choice is a different key, and a check record follows its options hash.

## 0.10.0-alpha.111 - 2026-11-12

- perf: a new fshw build no longer re-keys every options record (AUTOMATION-1616). `OptionsInputs.toolchain` named
  fshw's own assembly beside Ionide's and MSBuild's, so each release re-evaluated every project. The term stood for a
  change in how fshw evaluates a project, records what it read or files the options; the new
  `OptionsInputs.OptionsRecordSchema` constant carries that duty. Ionide and MSBuild are still named exactly. New:
  `OptionsInputs.toolchainOf`. A golden test pins a fixed request's options-inputs and options-record keys. As for check
  records, fshw 0.14.0-alpha.144's first evaluation is cold once more; the saving starts at alpha.145.

- perf: a new fshw build no longer re-keys every check record (AUTOMATION-1616). `CheckCache.toolchainIdentity` named
  fshw's own assembly (version and module version id) beside FCS and FSharp.Core, and every check-record key, every
  in-memory check-cache key and every test-evidence K_P folds it in, so each release made every workspace on every
  machine cold-scan (the alpha.143 canary: 0 checks replayed, 2842 started, with FCS and FSharp.Core unchanged). That
  term stood for a change in how fshw computes or files a check that makes an older build's records wrong; the new
  `CheckCache.CheckRecordSchema` constant carries that duty and is bumped by hand for such a change. FCS and
  FSharp.Core are still named exactly (`name@version/mvid`). New: `CheckCache.assemblyIdentity`, `CheckerBuild`
  (`current`, `keyIdentity`, `provenance`) and `producerIdentity`, which still names fshw's build for a test-evidence
  record's provenance. A golden test pins a fixture project's check-record key and every component, and fails with
  "bump the schema constant, then update the golden". **The release that ships this (fshw 0.14.0-alpha.144) changes
  the key once more, since the term is removed, so its first scan is cold too; the saving starts at alpha.145.**

- feat: `OutcomeStore.Store.Supersede` files a record as its key's ONLY record, deleting the key's older ones, and
  returns its size (AUTOMATION-1587). A lookup answers as before; only the history is gone, so a record that is
  rewritten rather than accumulated (an index) does not grow history for GC to trim oldest first. A record's outputs may
  name keys under `keeps` (`OutcomeStore.keepsOf`); while that record is its key's answer, `Gc` keeps each of them as if
  the caller had passed it in `keep`.

- feat: `OutcomeStore.Store.TryHistory` returns a key's records, or `Error` when a file at the key could not be read,
  where `History` and `Lookup` answer such a key as empty (AUTOMATION-1615). A reader asking whether a newer fail is
  filed must not take an unreadable record for none.

- feat: checks held back from filing behind a file with no check record are logged (AUTOMATION-1606). After each
  filing, the daemon logs `N check(s) not filed: provisional behind <file>, which has no check record in its project`,
  so a file that never gets a record (a check that never completes in that project) is visible instead of silently
  costing its project's tail, and every project downstream, a re-check on every start. A file with errors is not such a
  file: it is filed, and named by its content. The checks held for later filing are bounded by one per (file,
  registered project), each holding only the check's stored outputs, never its FCS objects; an entry checked under
  options since replaced is now released.

- perf: `OutcomeStore.Store.HoldsKey` answers whether a record is filed under a key from the directory listing alone,
  without reading, checksumming or decoding any payload (AUTOMATION-1609). TestPrune's task-cache read guard asks it
  once per file on every warm start. On a synthetic store the size of intelligence's (2,781 records of 120 KB), asking
  by reading each record read 327.6 MB of payload and allocated 3,007 MB. That is a lower bound, since TestPrune also
  parsed each payload. `HoldsKey` read none and allocated 3.4 MB, taking 76 ms against 1.6 s (`fshw-bench probe-cost`).
  A corrupt record still passes the probe. It becomes a miss, and is quarantined, where it is actually read.

- feat: `OutcomeStore.FiledWork` states the rule for work a plugin files box-wide and also caches per workspace
  (AUTOMATION-1609). `mayAnswerLocally` lets a per-workspace cache entry answer only once the store holds the work's
  record. `fileIfAbsent` files only when the key is absent. TestPrune's analyses use it; the analyzers' records
  (AUTOMATION-1585) are meant to use it the same way, through the state's `IFileCacheReadGuard`.

## 0.10.0-alpha.110 - 2026-11-12

- fix: an options record is no longer refused because a directory above the checkout changed, and is never filed under
  bytes it was not evaluated from (AUTOMATION-1602, AUTOMATION-1592). A probed path that was absent was judged by the
  change time of the nearest directory above it that exists, so an absent `~/Directory.Build.targets` was judged by `~`,
  which other processes change every few seconds, and on a busy machine most cold evaluations filed nothing. Which
  probes are absent is now recorded before the evaluation starts; outside the checkout, a probe absent before and after
  is unchanged (inside it the directory still judges, AUTOMATION-1438). The well-known files are probed only as far up
  as MSBuild looks: to the first `Directory.Build.props`, `Directory.Build.targets` or `Directory.Packages.props` found,
  further only when that file imports its parent, and to the first `global.json`. Separately, the filer read every
  input's change time and only then hashed the inputs, so an input rewritten between the two filed the old options under
  the new bytes' key and later starts replayed them; the inputs are now hashed before the change times are read and
  again after, and a difference is `Moved`. A filing hashes its inputs twice; the record format does not change.

- fix: a CTRF report whose string literals carry raw control characters is read, not refused as invalid JSON
  (AUTOMATION-1073). xUnit v3's JSON writer escapes only `\b \f \n \r \t` below U+0020, so one failure message with ANSI
  colour left a raw ESC that made the project's whole report unparseable: `tryVerdictReport` failed closed and the
  project's per-test attribution was lost. Every CTRF reader (`trySummary`, `tryVerdictReport`, `tryTestNames`) now
  escapes such characters inside string literals before parsing; a control character outside a literal is still
  not JSON.

- fix: the deps gate's mtime probe reads the dep files of a project's whole `ProjectReference` closure, not only its own
  (AUTOMATION-697). A workspace with no deps baseline that merged a `PackageReference` added to a referenced project only
  read the referencing projects as fresh, recorded their stale assets as the baseline, and failed every later check with
  `The namespace '…' is not defined`. Those projects now read stale and restore. A compile-item-only edit to a referenced
  project is still suppressed by the baseline.

- fix: `EarnedEvidence.fromCompletion` no longer counts an unfiltered RED project as whole-project coverage (AUTOMATION-1581).
  A run that ends early reports only the tests it reached, so such a project now stays in the evidence gap, and the next
  launch runs it whole until it passes. Coverage a green whole-project run already earned is still carried through.
  Exposure: on xUnit v3 4.0.0 the only confirmed route is `--stop-on-fail on`; a throwing class fixture and a crashed,
  timed-out or killed host are not routes. intelligence configures no stop-on-fail, so it had no confirmed exposure.

- fix: an outcome record the store cannot READ makes its key a miss, and stays where it is (AUTOMATION-1568). It was
  quarantined and the key answered from the rest, so an unreadable newest fail returned the older pass, permanently once moved.
  A record that reads back torn, mis-keyed or of an unknown schema is still quarantined. GC finds no readable record
  under such a key and evicts it as expired unless it is kept: a miss either way.

- fix: a check record's key no longer depends on which records existed when it was filed (AUTOMATION-1606). A record's
  `upstream` names each earlier file of its project by the API signature its check declared, but an earlier file with
  no record was named by its content instead. So a record for file k+1 filed before k had one became unreachable the
  moment k's record was filed: a reader then named k by its signature. Measured on intelligence, one late-filed record
  missed every later file of its project and of every project downstream (1,625 misses in one fresh workspace). An
  earlier file is now named only from its record, or from a pending check that would file it; a file the walk cannot
  name that way is unknown, and every key after it, in its project and downstream, is provisional: never read and never
  filed. A check behind an unknown file stays pending while its inputs hold, and is filed once that file is. An API
  change upstream still moves every key after it, and a body edit still moves only its own file's key (the early
  cutoff, unchanged). Records keyed with a content-named earlier file are no longer read, so after the upgrade a
  project with such records re-checks and re-files the files after that file once.

- fix: a scan checks a file compiled into several projects in each of them (AUTOMATION-1606). The scan claimed such a
  file for the first project to reach it (AUTOMATION-1432), so it was checked, and filed, in that project's context
  only: on intelligence each of 38 linked files had a record in exactly one of its 2–7 projects, and a forced rescan
  filed nothing more. Every other project of the file had no record of it, which under the key above leaves nothing
  after it there filable. The claiming project still publishes the file once; each other project now checks it too,
  unpublished, for its own record. A cold scan costs one more check per extra project of a shared file; a warm one
  replays them.

## 0.10.0-alpha.109 - 2026-11-11

- fix: the outcome store's GC no longer evicts one kind's records to pay for another's (AUTOMATION-1583). The store
  has one byte budget, and GC evicted the keys with the oldest newest record whatever their kind. On intelligence's
  store TestPrune analyses held 2.12 GB of the 2 GiB budget and check records 15.5 MB, and one GC evicted 13,504 check
  keys to make room for analyses. 92% of those analysis records were superseded: the same analysis re-filed by every
  checkout under the same key, while only the newest record answers a lookup. Over budget, GC now reclaims only from
  the kinds over their fair share (each kind may hold up to an equal split of the budget; what a smaller kind leaves
  unused goes to the larger ones), and from those kinds it deletes superseded records first, then the oldest keys. A
  kind within its share loses nothing younger than the TTL, the TTL still applies to every kind, and the total budget
  is unchanged. The record format does not change; the first GC after upgrading deletes the superseded copies of
  TestPrune analyses that every checkout re-filed, so that one GC frees far more than later ones.

- fix: a referenced output with F# quotations has one identity in every checkout (AUTOMATION-1582). `fsc` stores each
  quotation's pickle, which names its source file's absolute path, as static data of a nested value type
  `T_<size>Bytes@`, one per distinct size. The identity never hashed those bytes, but it hashed the metadata tables and
  heaps as laid out, so a root of another length renamed and re-sized those types, could regroup them (re-numbering every
  type after them) and moved every heap offset after their names. Measured on a 27,768-type assembly built from the same
  sources in two checkouts: only those names, sizes and the offsets after them differed, and every check of every
  dependent file missed. Tables are now hashed by what each row names (strings, blobs and GUIDs by value, signatures by
  shape, type definitions by rank, those value types and their layout rows left out), and the schema is `pe-v2`, which
  re-keys every record that names an output once: after the upgrade, the first scan in each workspace is cold (no check
  record replays) and the outcome store refills once.

- fix: `WaitForScan` answers with the caller's own scan request, not with a generation another scan reached first
  (AUTOMATION-1567). A client's `Scan` admits its request behind a scan already in flight; when that scan completed
  before the client's `WaitForScan G` arrived, the generation was already past G and the wait returned green at once. If
  the request then failed, no reply carried the failure and the host rested on the earlier scan's evidence. While the
  latest admitted request is unsettled the waiter now waits for it, and once it has failed the waiter receives that
  failure, whatever the generation. A request that succeeded, or an earlier failed scan superseded by one that succeeded,
  still answers at once.

- fix: the tree hash accounts for every symlinked directory under `src/` or `tests/` (AUTOMATION-1563): one pointing
  inside the repository is hashed under the link's path; one pointing outside it is never followed and is a recorded hole
  (`skipped`). A checkout under a directory named `bin` or `obj` now hashes its sources. The algorithm is now
  `fshw-tree-sha256-v4`: what is hashed changed, so every verdict written under v3 stops applying ONCE. A consumer's
  first `check` after upgrading reports NO VERDICT (exit 3) until it has verified the tree again; intelligence's pin bump
  will see exactly that once.
- fix: the watcher, the excludes and compile-item filters read `bin/` and `obj/` relative to the repository or the project,
  not anywhere in the absolute path (AUTOMATION-1563). A checkout under `~/bin/` was read as build output and never checked.

## 0.10.0-alpha.108 - 2026-11-11

- fix: a repeated `check` on an unchanged tree no longer goes red on coverage (AUTOMATION-1530). A test run replayed from the
  cache said it started "now, less its length", which could be later than the coverage report the original run wrote, so the
  report read as stale. The cache now records the run's real start and reads it back as UTC; it had come back as local time, which made every
  report read as older east of Greenwich. A report that is really missing is still refused.

- fix: a run asked for before a daemon's first discovery has begun waits for the model instead of launching without one
  (AUTOMATION-887). A cold daemon serves first and its startup scan restores before it discovers, so `ProjectModel()` read
  `Unobserved` for those seconds, and a launch only waited on `Rediscovering`. The run took its reading as "no model",
  and when the first model arrived its whole result was revoked on an unchanged tree. A daemon now declares the discovery
  it is about to perform before it serves, and readers see `Rediscovering` until the first attempt begins or its startup
  scan ends without one.

- feat: `ReleaseIfSole`, an RPC that stops the daemon only when it finds no other open connection and no run claim
  (AUTOMATION-1197). The daemon decides, so a client holding a connection and no claim (a `test-rerun` on the daemon, a
  `status` reader) is counted, and a claim taken between a client asking and the daemon answering is seen. The caller's
  own closing connection is allowed a second to go.

## 0.10.0-alpha.107 - 2026-11-09

- feat: a diagnostic-only red in a file the change did not touch is re-checked once before a verdict is graded, whatever
  raised it (AUTOMATION-1124). `SuspectRecheck` covered only the `fcs-internal` class. A failing ERROR-severity entry from
  `fcs`, `analyzers` or `lint` now qualifies when no other kind of red is on the ledger and this daemon saw no edit to the
  file, so a real compile error (which fails the build) costs no second pass. Warnings are left out: a standing one would
  pay for a re-check on every tree. Each re-check files a `SuspectRecheck.Receipt` in the outcome store, keyed by tree, so
  it survives a daemon restart.

## 0.10.0-alpha.106 - 2026-11-08

- fix: a file compiled into two projects (a linked `Compile Include`) is checked under each project
  without one check cancelling the other. `CheckPipeline` kept its running checks by file alone, so
  a change batch's check of the file under its second project found the first project's check
  running, read the other project as a changed snapshot ("snapshot key changed") and cancelled it,
  or gave way to it and returned nothing: one project's answer for the file was dropped on every
  batch that reached both. Running checks are now kept per file and project; joining, superseding
  and giving way are decided between checks of the same file under the same project
  (AUTOMATION-1030).
- fix: the box-wide outcome store's default byte budget is 2 GiB (was 256 MB), and GC logs what
  it evicted, why and by kind. On a large repository one tree's TestPrune analysis records alone
  exceeded 256 MB (about 120 KB a file over 2731 files), so a cold daemon's own GC evicted the
  first analyses it had filed, then the check records. A fresh workspace demanded those files
  live, and no log said why (AUTOMATION-1506).
- fix: supervised work whose owner was cancelled before it returned no longer completes Ok. `Queue.Close`
  cancels a live request with `CancelAsync`, which marks the owner at once but cancels the work's
  linked token from a pool callback; a work that returned before that callback ran was accepted, so
  a closed queue's receipt could succeed. `execute` now checks the owner's token as well
  (AUTOMATION-1509).
- feat: a restart after an edit that keeps a file's API signature checks only that file (AUTOMATION-1507,
  ADR-059 §14's early cutoff). A scan declares the checks it dispatches (`CheckPipeline.ExpectChecks`,
  `EndExpectedChecks`). A file whose check record misses only because an earlier file of its project has
  none waits for that file's check, then looks again with the earlier file named by the API signature it
  just declared, read from the pipeline's pending checks before anything is filed. The projects downstream
  are keyed the same way. Before, every later file and every dependent was checked in FCS at once, though
  their records were on file. An edit that changes the signature still re-checks the files after it, and a
  scan with no records waits for nothing. `CheckRecords.Walk` takes an optional memo of store reads.
- feat: shared task-cache namespaces nothing uses are reclaimed. Opening a repository's stores (the
  daemon, `fshw invalidate`) marks its namespace used and removes, at most 64 per pass, the others
  that are empty after a day or unused for 30 days. Before, nothing removed one, and a harness that
  made a namespace per run left 40 behind (AUTOMATION-1424).
- feat: `RefAssemblyFreshness` says whether a project's published reference assembly is the one the
  compiler last wrote, and repairs it (AUTOMATION-1498).
- fix: the "NO timeout" warning is logged when a child with neither a timeout nor a launch deadline
  is spawned, and names its command ("spawning `sh` with NO timeout"). It was logged when
  `ProcessBounds.silent` built the bounds, so a file command logged it at registration, before any
  child existed, and named none.
- fix: a scan request that is cancelled no longer crashes the scan-signal agent. Its waiters are
  answered with the cancellation; before, `fshw` read the cancelled receipt's missing exception,
  the agent stopped, and every later wait for a scan hung.

## 0.10.0-alpha.105 - 2026-11-04

- Finish: AUTOMATION-1489 the wedge monitor reads the host's awake stamps, the age fshw status reads
- Finish: AUTOMATION-1489 fshw status and the verdict judge a wedge on the daemon's awake age
- Finish: AUTOMATION-1488 product deadlines run on the awake clock
- Finish: AUTOMATION-1456 one process-alive probe, and each caller's reading of an unknown
- Finish: AUTOMATION-1486 a hosted session marks its root before its attach is answered

## 0.10.0-alpha.104 - 2026-11-04

- Finish: AUTOMATION-1481 a host connection that fails before its preamble says so
- Finish: AUTOMATION-1482 a fresh workspace answers TestPrune's replayed checks from filed analyses
- Finish: AUTOMATION-1479 a check record keys only the references its project compiles against
- Finish: AUTOMATION-1480 a commit id SourceLink stamps in moves no check record's key
- Finish: AUTOMATION-1478 check records name a referenced output by what a check reads, not its checkout path

## 0.10.0-alpha.103 - 2026-11-03

- feat: `TestFailureClearance` (AUTOMATION-1444). A test fail record can name its failed tests
  in its outputs (`outputsOf`, `failedTestsOf`). A later passing run at the same key files a
  clearance of that fail (`clearanceOf`, keyed by `keyOf` on the fail's key and run). Under
  `check`, `lookupForCheck` reads a cleared fail as a pass. A fail is cleared only when every
  failure is named, the later run passed each one, and the pass was filed strictly after the fail.

## 0.10.0-alpha.102 - 2026-11-02

- feat: `Json.tryBool` reads a boolean field, and `Json.tryReadDocument` applies a reader to the
  root of a text that parses as JSON and returns `None` for one that does not.

- refactor!: a plugin command declares the schema of its reply. New `Plugin.ReplySchema`
  (`Typed` with a versioned id the plugin owns, or `Raw` with the reason it is free-form) and
  `PluginCommand.Declared`, built by `PluginCommand.typed` and `PluginCommand.raw`. A command that
  declares nothing is `ReplySchema.undeclared`. `HostServices.RegisterCommand` takes the schema
  too. New `PluginHost.RunCommandReply` returns it with the reply; `RunCommand` still returns the
  reply alone. `Ipc.CommandReply.Output` carries the schema on the wire (`replySchema` or
  `rawReason`). An output without one, as a daemon of the previous build sends, is
  `Unrecognised`. New `Ipc.declaredOutputReply`.

- refactor!: command replies are tagged on the wire. `RunCommand`, `RunCommandFor`, `FormatAll`
  and `RerunPlugin` answer `Ipc.CommandReply` as `fshw-reply-v1` JSON. The cases:
  - `Output`: a plugin command's own output;
  - `UnknownCommand`: replaces the `fshw-unknown-command:` sentinel;
  - `Statuses`: a re-run's statuses;
  - `Refused`: replaces a re-run's `{"error": …}`;
  - `Formatted`: a format summary.

  `CommandReply.parse` reads a reply into `ReplyReading.Tagged` or `Unrecognised`; an untagged
  reply, as a daemon of another fshw build sends, is the latter. `Ipc.isUnknownCommandReply` and
  `UnknownCommandSentinelPrefix` are gone. `unknownCommandReply` and the new `commandOutputReply`
  build the tagged wire form.

- refactor!: the `ScanStatus` answer is typed. New `ScanProgress` module: a `Progress` union
  (`Idle`, `Discovering`, `Checking` with counts, elapsed time and cache hits/misses, and
  `Complete` with registered and unchecked counts), `render` (the exact line `status` and
  `WaitForScan` showed before), `toJson` and `parse`. `DaemonRpcConfig.GetScanStatus` returns a
  `Progress`. `ScanStatus` answers `fshw-scan-status-v1` JSON, with the wedge report in its own
  field. `WaitForScan` still answers the rendered line. New `Daemon.ScanProgress`;
  `Daemon.FormatScanStatus` renders it.

- refactor: a check result's project options are never null. `FileCheckResult.suppression` and the in-memory check cache no longer guard against a null `ProjectOptions`: every result the pipeline builds carries the options it was checked under. Test fixtures use the shared fixture script's real options; the few tests of a description that throws inject the null explicitly (`TestHelpers.withUndescribableOptions`).

- refactor!: an action key's value is a parsed `ActionKey.KeyValue`, and the outcome store takes
  it (ADR-059 §2). `ActionKey.Value` is a `KeyValue`; `.Text` is the filed spelling. `Store.Lookup`,
  `LookupWithOutputs`, `History` and `DirectoryOf` take a `KeyValue` or the `ActionKey` itself, and
  `Gc` keeps and returns `KeyValue`s. The store no longer re-checks a value it is handed: text is
  parsed where it enters, from a record directory's name, an options index record's
  `optionsKey`, or a `test-scope` reply. An index record whose `optionsKey` is not a key now reads
  as "the filed inputs are unreadable"; before, it was looked up and read as "the filed options
  are gone". Either way it is a miss. `ActionKey.valueOf` is gone (use `.Value`). No key or record
  byte changes.

- refactor!: a check result carries exactly the FCS objects it has. `FileCheckResult.ParseResults`
  is gone; the parse travels in the state: `FullCheck of parse * check`, `ParseOnly of parse`, and
  `Replayed of CheckOutputs`, which has neither. A replayed result no longer carries a null parse
  tree, so lint's "no parse results" skip and its null check are gone. New:
  `FileCheckResult.requireParseResults`, which throws `ReplayedResultException` for a replay, as
  `requireTypedTree` does. The `"full-check-null"` marker that `fcsCheckSignature` and
  `usedSignaturesHash` gave a null check result is gone too. Only test fixtures built one; they now
  use a real parse and check.

- **BREAKING (API):** a resolved idle-exit window is a `PositiveMinutes` from config to timer
  (AUTOMATION-1445). `IdleExit.resolveThreshold`, `resolvePressureFloor`, `ResolvedIdleExit.ThresholdMin`,
  `effectiveThreshold`, `IdleExitDeps.BaseThresholdMin`/`PressureFloorMin` and
  `DaemonOptions.IdleExitMin`/`PressureIdleFloorMin` now carry `PositiveMinutes` in place of `int`. The
  daemon no longer re-checks `minutes > 0` before arming the timer, and the timer no longer relies on a
  comment saying its window is positive. Windows, log lines and exits are unchanged.

- **BREAKING (API):** `DepsFreshness.Freshness.Stale` carries a `StaleReason`: `AssetsMissing`, or
  `DepsNewer` with the assets' write time and the dependency files written after them
  (AUTOMATION-1445). `Stale` used to mean either fact, so the gate re-checked the assets on disk before
  letting a matching content baseline vouch for them, and the log re-filtered the files to name them.
  The baseline now vouches only for `DepsNewer`, and the log describes the reason the probe found.
  `compareFreshness` takes each dependency file with its write time. Gate decisions are unchanged.

- refactor: `check`, `options` and `format` records are built by one function,
  `OutcomeStore.Record.ofAction` (new): an action that ran no tests, untimed and outside any
  test run. Each filed record is unchanged.

- refactor!: an options index record's listing kind is parsed where it is read (ADR-059 §18).
  `OptionsRecords.Listing.Kind` is a `ListingKind` (`Files`, `Directories`, `Entries`), not a
  string. An index naming any other kind is "the filed inputs are unreadable"; before, it was
  listed as files and keyed under a label no evaluation had read. Every key label and record is
  spelled as before (`ListingKind.token`). New: `ListingKind.token`, `ListingKind.tryParse`.

- refactor!: a `check` record's diagnostic severity is parsed where the record is read
  (ADR-059 §17). `StoredDiagnostic.Severity` is an `FSharpDiagnosticSeverity`, not its `%A`
  spelling, so a record naming a severity FCS does not have is a miss in
  `CheckOutputs.tryOfJson`. Before, it was read as a record and threw `InvalidOperationException`
  later, in `FileCheckResult.diagnosticsOfOutputs`, inside whichever plugin consumed the replay.
  New: `StoredDiagnostic.severityToken` and `severityOfToken`. A record's bytes and key are
  unchanged.

- refactor!: a lookup verdict's requirement names parsed key values (ADR-059 §3).
  `LookupVerdict.Requirement.Alternatives` is an `ActionKey.KeyValue list list`, and `decide`
  takes a `KeyValue -> Outcome option` lookup. New: `ActionKey.KeyValue` (constructed only by
  `KeyValue.tryParse`, which accepts exactly what `isValue` does, or by `ActionKey.valueOf` from a
  created key). A requirement can no longer hold an
  `ActionKey` whose value was never folded from its kind and inputs, which the shadow built for
  each K_P key it was handed.

- **BREAKING (API):** `IdleExit.IdleExitConfig.Minutes` and `IdleExit.PressureFloorConfig.Minutes` carry a
  `PositiveMinutes`, built only by `PositiveMinutes.tryCreate` (AUTOMATION-1445). A zero or negative
  window could be constructed and was discarded when resolved; it can no longer be built. Both
  parsers (`.fshw.json` and `FSHW_IDLE_EXIT_MIN`) already read a non-positive number as disabled, so
  configuration behaves as before. Code that built `Minutes n` builds `Minutes window` from
  `PositiveMinutes.tryCreate n`.

- refactor: `PidFile` reads a pid file in one place (AUTOMATION-1445). The daemon pid file was parsed
  by four readers with three rules (any integer, a positive one, or a crash on text); the endpoint
  resolver, `fshw headroom`, `fshw stop` and the repository host now share `PidFile.parse`, which
  holds only a positive pid. New public module; nothing removed.

- fix: a shutdown that lands during a kill escalation names that tree (AUTOMATION-1425). A kill that
  does not return is escalated (SIGTERM, then SIGKILL) on the thread that asked for it, which logs
  the outcome when it finishes; a daemon that exited right after its shutdown cut that line off, and
  nothing said what was killed and what survived. Shutdown now waits for an escalation in flight,
  bounded by the escalation budget, and books one still running as LEAKED with what it had
  established: the signals sent, the members gone, and the members not yet accounted for.

- fix: the first daemon in a checkout files its projects' options when it wrote outside them while
  they were evaluated (AUTOMATION-1438, ADR-059 §24). On intelligence, test-prune's registration
  creates `coverage/` in the checkout root 0.26 s before the first evaluation starts, inside the
  racy window it is judged from. The root is the directory the absent root-level
  `Directory.Build.targets` and `Directory.Packages.props` are judged by, and it lies outside every
  project, so the evaluation was refused and never evaluated again: the first plain start after a
  fresh workspace's gate then spent 12.2 s evaluating. An input that is not there, whose directory
  moved, is now evaluated once more under the same rule as a write inside the projects, and the
  clean second evaluation is filed. "not filed" now names an input outside the projects when one
  moved, and how many moved.

## 0.10.0-alpha.101 - 2026-11-01

- perf: recording a check's analysis outcome (`AnalysisFileEvidence`) reads the file's suppression
  only when the check has an error to judge (AUTOMATION-1441). A suppression only silences errors, and
  building one parses the file's `#nowarn` lines and every compiler flag: about 0.1 ms per file,
  most of test-prune's per-file replay of a restart, for files that almost never have an error.
  Measured on this repository's 646 replays: 80–120 µs fell to 5–6 µs per file.

- fix: the second options evaluation of a never-built checkout starts only once the clock is past the
  racy window after the first load returned (AUTOMATION-1438). The wait truncated a fractional
  millisecond, so on Linux the second evaluation started up to 1 ms inside the window and was refused
  for the first design-time build's own write. It also waited only for the latest change among the
  first evaluation's inputs, which misses a write only the second evaluation's inputs name.

- fix: options records no longer key the runtime's internal knobs (`DOTNET_INTERNAL_*`) unless the
  evaluation's files name one (AUTOMATION-1438, ADR-059 §18). The detached launcher sets
  `DOTNET_INTERNAL_ThreadSuspendInjection=0` for the daemon it starts, and every `DOTNET_*` variable
  was keyed, so options filed by a gate-started daemon missed in a plainly started one, and the
  reverse: a 10 s evaluation on a 25-project repository. The knob configures the process hosting
  MSBuild, never what MSBuild reads.

- feat: `DispatchBatch` lets a plugin's `CacheKey` share work that reads the disk across one
  batch of queued events (AUTOMATION-1437). A batch is the event a plugin's loop takes plus every
  message already waiting then, so the work is no older than any event it answers. A key that
  answers from such work calls `DispatchBatch.Reuse()`; a hit under it replays, and a miss is keyed
  again outside the batch before the handler runs, so a result is only ever stored under a key
  that read the disk for its own event.

- perf: a replayed check result (`checkRecords`) is published without a place under the live-results
  bound (AUTOMATION-1437, ADR-054). It holds no FCS objects, only what its record filed, so the
  bound has nothing to bound in it. A restart that answered its checks from records published them
  at the pace of the slowest plugin's fold: on a 2,674-file repository it waited about 6 s behind
  one plugin's unrelated work, then ran in lockstep with each plugin's per-file cache replay.
  `LiveResults.Bound.HoldFor` takes the result and holds a place only for a live one.

- fix: an options evaluation that its own design-time build changed is evaluated once more and
  filed (AUTOMATION-1438, ADR-059 §18). The first evaluation in a checkout that was never built
  writes each project's generated compile items under `obj/` and creates `bin/`, while it is being
  evaluated, so the filer refused it and the next start evaluated again (10 s on a 25-project
  repository). When every input that moved is in a requested project's own directory, the loader
  evaluates once more; that design-time build writes nothing, and its result is filed. A second
  move, or one outside the projects, still files nothing.

## 0.10.0-alpha.100 - 2026-10-31

- fix: a file compiled into several projects of one tier is checked under the same project in
  every daemon (AUTOMATION-1432). The scan checks such a file once, under the first project of
  its tier, and `ProjectGraph.GetParallelTiers` listed a tier in hash order, which .NET seeds
  per process. With `checkRecords` on, a restart could check the file under a project with no
  record for it, and then miss every record compiled after it there: a clean restart on a
  25-project repository still started up to 28 FCS checks. A tier is now in ordinal path order.

- feat: `Ctrf.tryTestNames` and `Ctrf.tryReadTestNames` read the names of a report's failed and
  passed rows (AUTOMATION-1428). They return `None` when a failed row has no name.

- fix!: the idle-exit line names the memory-pressure reading it acted on (AUTOMATION-1391): the
  macOS kernel level (`kern.memorystatus_vm_pressure_level`, e.g. `level 2 (warning)`) or, where
  the kernel gives none, whether the GC's high-memory-load mark was crossed. It said only that
  pressure had shortened the window. **`IdleExitDeps.Pressure` is now `unit -> PressureReading`**
  (was `unit -> bool`); production wires the new `IdleExit.readPressure`. `readMemoryPressure` is
  unchanged.

- fix: a change batch that replaces the project model seals the new model even when none of
  its checks completes (AUTOMATION-1393). The model change retires the previous cohort seal,
  and the batch skipped its seal when it dispatched no result, so the new model had none. A
  daemon that runs tests grades its test evidence through the seal, and with none it graded
  the run ungated: a checkable file that no analysis covered refused nothing. The seal now
  names each such file as a refusal, as a batch with at least one completed check already did.

- fix: the `#nowarn` reader that works around FCS ignoring `#nowarn` for `--warnaserror`
  codes accepts every form F# does: `#nowarn 57`, `#nowarn FS0057` and `#nowarn "FS0057"`
  as well as `#nowarn "57"` (AUTOMATION-1395). Only the last was read, so a file using the
  others kept its suppressed code as an error. A line that merely starts with `#nowarn`
  (`#nowarnings`) and the text of a trailing `//` comment are no longer read as codes.

- fix: a change batch restores the projects whose deps it changed before it re-discovers them,
  as the scan already did (AUTOMATION-1392). The batch re-discovered first and let the deps gate
  restore each stale project when its tier came up, so every restore rewrote an assets file the
  batch's model had just been loaded from: the batch checked files under the old package graph,
  and the next scan re-discovered the workspace again ("a restore changed the package graph").
  Measured on a one-project fixture whose dep edit adds a package: 3 model loads before, 2 after;
  the batch's restore now runs before its model load, not after it. A failed preflight restore is
  still reported as the project's deps failure.

- fix: a daemon whose root is spelled through a symbolic link (`/var` is `/private/var` on
  macOS) no longer re-discovers its workspace on the first watcher echo of each unchanged
  project file (AUTOMATION-989). FSEvents reports real paths, while the project-content
  tracker, the loader's options and the registered files use the configured root. The daemon
  now resolves its root's real spelling once and respells every watcher path under the
  configured root before comparing it (`respellPathUnderRoot`), so an echo of bytes the model
  already holds is recognised, and a source edit is no longer checked under both spellings.
  The paths a preprocessor reports rewriting are respelled the same way before their echoes
  are suppressed, so a rewrite named under the real path does not re-trigger itself.

- feat: `RunClaim.survey` returns the held claims and the claims whose process died without
  releasing them, and deletes only the died claims its caller says are retired (AUTOMATION-1420).
  `RunClaim.live` no longer deletes abandoned claims: a SIGKILLed check's claim is the only
  evidence that it ran, so it stays until a verdict published after it makes it moot.

## 0.10.0-alpha.99 - 2026-10-30

- test: `ProcessHelper.TeardownPatience` (internal) puts a floor under the waits of an accounted
  teardown: its process-table read, its stop grace and its deepest-first step (AUTOMATION-1414).
  Production installs none; a test of a real teardown installs a hang cap, so a `ps` slower than
  the 10 s `TeardownBudget` on a saturated box no longer turns its claim into "tree termination
  UNKNOWN".

- fix: a daemon shut down while it owns work says so, and repairs what the killed work left
  (AUTOMATION-670). `fshw stop`, a signal or a `.fshw.json` edit cancels the daemon, and the build
  it was running is killed mid-write: a 132-byte assembly that MSBuild then treats as up to date,
  because it is newer than its sources. The daemon now writes `.fshw/interrupted.json` at the
  instant it is cancelled, naming the work it owned (nothing for an idle daemon), and logs it ahead
  of the killed build's `exit=137`. The next scan re-stamps every source it dispatches before the
  build sees them, so the next build recompiles instead of trusting the half-written output, and
  clears the record. `Interruption` is the module.

- fix: the native FSEvents start-retry budget is sized from the refusals actually seen
  (AUTOMATION-1109). macOS refused the stream for 50 s and 71 s in the two real episodes,
  and the old 100/300/900 ms budget (1.3 s) rescued neither. `NativeStartRetry.defaults` now
  waits exponentially from 100 ms, each wait capped at 15 s, at most 90 s in total (85.5 s
  over 12 retries), then fails closed as before. Each refused attempt logs `attempt n of N`
  with the backoff spent so far, and a start that succeeds on a retry logs the attempt it
  started on. A healthy start still pays no delay.

- build: package versions come from Directory.Packages.props (Central Package Management, now
  repo-wide; AUTOMATION-1367). A packed FSharp.Core (and, where referenced, FSharp.Compiler.Service)
  dependency is a floor at the same exact pin (>= 10.1.402, >= 43.12.402) rather than an `[x]` range,
  as TestPrune's packages already declare it.

- feat: `OutcomeStore.readAll root` reads every record in a store directory, oldest first,
  for analysis (AUTOMATION-1368). Unlike a lookup it quarantines nothing: a file a lookup
  would move aside is counted in `Scan.Unreadable` and left where it is.
- build(deps): remove FSharp.Data.Adaptive (was 1.2.26)
- build(deps): remove Ignore (was 0.2.1)
- build(deps): remove Ionide.ProjInfo (was 0.74.2)
- build(deps): remove Ionide.ProjInfo.FCS (was 0.74.2)
- build(deps): remove MessagePack (was 2.5.303)
- build(deps): remove StreamJsonRpc (was 2.25.29)

## 0.10.0-alpha.98 - 2026-10-30

- feat: `OptionsRecords`, persisted project options (ADR-059 §18, AUTOMATION-1372). With
  `DaemonOptions.OptionsRecords` on, the daemon's MSBuild loader files each evaluation in the
  one outcome store, as two records beside the `check` records:
  - `options-inputs`, keyed by the request (checkout root, project files, toolchain, SDK,
    global properties), naming what the evaluation read;
  - `options`, keyed by the request and the current state of every one of those inputs.
    It holds Ionide's `ProjectOptions`, without the `AllProperties` and `AllItems` dumps.

  `OptionsInputs.list` finds the inputs by evaluating each project again through a
  recording MSBuild file system: every file read, every path probed (`Exists`, a skipped
  import, the files found walking up), every directory listed (wildcard imports, item globs),
  plus each resolved import, the package assets, generated compile items and every variable
  named as `$(Name)`.
  A restart over byte-identical inputs replays the options with no evaluation. An evaluation
  in which a project failed, or whose inputs changed while it ran, is never filed. Measured:
  a restart on intelligence takes 0.11 s instead of 8.2 s; one on FsHotWatch takes 0.06 s
  instead of 3.6 s.
- build: `FsHotWatch` compiles against the SDK's `Microsoft.Build` and
  `Microsoft.Build.Framework`, unshipped, as Ionide.ProjInfo uses them. They are not package
  references, so no MSBuild dependency becomes app-local.

- feat: a daemon with check records on logs, as it stops, how many checks it answered from
  records, how many it started in FCS and how many a plugin demanded
  (`check-records: this daemon: …`; ADR-059 §17 step 3). The restart test reads it: a
  daemon restarted over an unchanged tree replays every file with 0 FCS checks and 0
  demands, and an edit made while it was stopped re-checks only the edited file and the
  files after it.
  - `IFileCacheReadGuard`: a plugin state can refuse to READ a `FileChecked` task-cache
    entry it still WRITES. A refused replayed check is demanded live.
  - `ISkipsOutOfRepoFiles`: a plugin state that never inspects a compile item outside the
    repository has a replayed check of one answered without a demand.

- feat: a check answered from a `check` record is `FileCheckState.Replayed` (ADR-059 §17,
  AUTOMATION-1361). It carries what the check reported, and no FCS objects.
  - **What reads a replay.** The FCS ledger, the cohort seal, `PluginHost`'s checked-file
    set, `fcsCheckSignature`, `usedSignaturesHash` and `ApiSignature.ofCheck`.
    `FileCheckResult.diagnostics` rebuilds the `FSharpDiagnostic`s.
  - **A plugin never sees one in `Update`.** With no cached answer for it, the framework
    demands a live check (`PluginHostServices.DemandCheck`,
    `CheckPipeline.CheckFileLive`) and runs `Update` on that. A demand that does not
    complete fails the plugin.
  - **Code that needs the typed tree throws on a replay** (`requireTypedTree`,
    `ReplayedResultException`). It never degrades.
  - **The daemon** files records after each scan and change batch while
    `DaemonOptions.CheckRecords` is on.
- fix: `ApiSignature` names an entity's members and nested entities in ordinal order. FCS
  enumerates members in an order that is not stable across processes (a union's generated
  `IsX` properties, on intelligence), so one process's signature for the same file differed
  from another's.

- feat: `CheckRecords`, the persisted check-result store (ADR-059 §14, §17,
  AUTOMATION-1361). A `check` record holds:
  - a file's diagnostics;
  - `fcsCheckSignature`;
  - `usedSignaturesHash`;
  - its API signature.

  It is filed in the one outcome store under a canonical key, and earlier files are named by
  the signatures in their own records, so writer and reader compute the same key.
  `CheckPipeline` gains `?checkRecords` and three members: `PersistCheckRecords` (it files,
  in compile order, every check whose inputs still hold), `ReplayCheck` and `ReplayProject`
  (both read the store and never call FCS). `OutcomeStore` records may carry an optional
  `outputs` object (`RecordWithOutputs`, `LookupWithOutputs`). Nothing in the daemon uses
  either yet.

- fix: whether a referenced assembly is a type provider is remembered per file CONTENT, not
  per write time (ADR-008, ADR-059 §6, AUTOMATION-1200). An assembly copied or restored under
  its old write time (`cp -p`, `rsync -a`, a checkout) is judged by its new bytes. The hash
  comes from the shared `CheckCache.FileContentHasher`, so an unchanged file is not re-read.

## 0.10.0-alpha.97 - 2026-10-29

- feat: `ActionKey`, `OutcomeStore` and `LookupVerdict` (ADR-059, AUTOMATION-1362). `ActionKey`
  is one content key for every action: a length-prefixed fold of labelled input digests, with
  `moved` naming the labels that differ. `OutcomeStore` files immutable, self-verifying outcome
  records under that key (temp file and rename, a checksum envelope, history per key with the
  newest answering and a fail outranking a pass at the same instant, quarantine, and GC by TTL
  and byte budget). `LookupVerdict.decide` is the verdict as a pure lookup over those records.
  Nothing decides with them yet: the CLI's shadow mode is their only consumer.

## 0.10.0-alpha.96 - 2026-10-28

- fix: a cancelled scan or change batch can no longer crash the daemon (ADR-056). In
  `runDependentChecks`, a check still in flight after the run returned cancelled the
  run's token source from its own continuation, after the run had disposed it. The
  resulting `ObjectDisposedException` on a pool thread ended the process: the test host,
  in GitHub CI run 40782595728. The source is no longer linked or disposed; the
  caller's cancellation reaches it through a registration that is disposed instead.

- feat: a project's checks wait for the projects it references, not for its whole
  dependency tier (ADR-056, AUTOMATION-683). The scan and the change batch used to check
  tier by tier, so one slow project held back every project in the next tier, whether or
  not they referenced it. Both now run through `Daemon.runDependentChecks`: one queue of
  runnable checks, bounded by the check concurrency bound across every project, with each
  project's retry rounds kept per project. A scan decides the deps gate and its file
  claims for every project before it starts. `ScanMetrics` `RetryRounds` now sums extra
  rounds over projects rather than tiers. `Daemon.runChecksWithRetry` is removed.

- feat: a change batch publishes its cascade as each check returns (ADR-055,
  AUTOMATION-683). It used to keep every cascade result until the last tier had
  finished, so a signature change near the root held one FCS result per re-checked
  file, outside the live-result bound. A cascade result now takes its place among the
  live results as soon as its check returns, and a result waiting for one holds back the
  rest of the cascade. The changed files themselves are still held until the cascade is
  decided.

- feat: the check results a daemon's plugins hold at once are bounded (ADR-054,
  AUTOMATION-683). A scan or change batch used to dispatch each `FileChecked` result as
  its check returned, so plugins slower than the checks held up to one result per file.
  A producer now takes a place first (`LiveResults.Bound.Hold`), and the new
  `PluginHost.EmitFileChecked(result, place)` gives it back once every subscriber has
  committed the result or failed it. Past the bound, the producer waits, and the scan
  starts no further check meanwhile. New `DaemonOptions.LiveResultBound` (default
  `LiveResults.DefaultBound`, twice the processor count), the `PluginHost` argument
  `liveResultBound`, `PluginHost.LiveResults`, and a per-session `liveResults` object in
  `status --repository`. `Daemon.runChecksWithRetry`'s `emit` is now asynchronous.

- feat: a job can declare a weight (ADR-053, AUTOMATION-1299, AUTOMATION-682). New
  `JobSpec.Weight` (1 for `JobSpec.interactive` and `JobSpec.bulk`) and
  `JobSpec.weighted`, which refuses a weight that is not a positive finite number. A slot
  held for a job of weight `w` charges its lane `w` times its slot-time, and sessions are
  served by that charge, so a declared heavy job is admitted proportionally less under
  contention. New `Lane.Release(job)` gives back a slot at its job's weight; `Lane.Run`
  uses it. `LaneStatus.Charged` (`chargedMs` in `status --repository -a`) reports the
  weighted charge beside the raw `Held`. With every weight 1, admission is unchanged.

## 0.10.0-alpha.95 - 2026-10-28

- feat: sessions are served by measured slot-time (ADR-051, AUTOMATION-682). A freed slot
  goes to the first waiting session, in turn, whose slot-time held is within
  `FairnessQuantum` (100 ms) of the least any competing session has had. A session with
  ten-times-longer jobs gets a tenth of the grants rather than ten times the slot-time. An
  aged bulk job now ranks above interactive work and is always served in turn. A session
  that wakes catches up to the least service of the sessions that kept working, so it
  does not come back with banked credit. New `FairnessQuantum`.

- fix: a check's slot is recorded at the moment it is granted (AUTOMATION-682).
  `CheckPipeline` used to acquire a slot and then take charge of it in a separate step.
  If a cancellation checkpoint landed between the two, the slot would be stranded. Today
  no `do!` sits between them, so the window is not reachable, but one added later would
  have reopened it. The grant now sets a flag under the scheduler's lock, and a `finally`
  gives back a slot that no code has taken charge of. New internal
  `Lane.Acquire(job, ct, onGrant)`.

- fix: a scheduler acquisition whose caller is cancelled before it runs no longer queues
  (AUTOMATION-682). `Lane.Acquire` used to queue as soon as it was called, before the
  async that registers the give-up had run. A cancellation observed in between left a
  waiter that nobody removed, and the slot later handed to it was never released, so the
  scheduler's capacity shrank by one. Acquisition now happens only when the async runs.
  New `Lane.Run(job, work)` holds a slot for exactly as long as `work` runs, and gives it
  back on success, failure or cancellation, including a cancellation in the moment
  between the grant and the start of the work. Found by GitHub CI run 40682599280.

- feat: a repository host bounds its sessions' heavy child processes with one process
  scheduler (ADR-050, AUTOMATION-682). New `DaemonHosting.withProcesses`,
  `HostingSeams.Processes`, `PluginHost ?processes` and `PluginHost.Processes`,
  `Daemon.Processes`, `PluginHostServices.Processes` and `PluginCtx.Processes` (this
  session's lane; `None` for a per-worktree daemon). `status --repository` gains each
  session's `processAdmission`. `WorkScheduler.fs` now compiles before
  `PluginFramework.fs`. Code that constructs a `PluginCtx` or `PluginHostServices` must
  set `Processes`.

- feat: every scheduler acquisition carries a `JobSpec` (ADR-049, AUTOMATION-682 /
  AUTOMATION-681 slice 7). New `JobClass` (`Interactive`, `Bulk`), `JobSpec` with
  `JobSpec.interactive` / `JobSpec.bulk`, `Lane.Acquire(job, ct)`, `DefaultAgingBound`
  (5 s), `ClassStatus` with `ClassStatus.payload`, and `LaneStatus.Interactive` / `Bulk`
  (the `admission` object gains `interactive` and `bulk`). A freed slot goes to the first
  lane in turn whose next waiter is interactive or bulk aged past the bound, else to the
  first lane in turn. `CheckCaller.withinBulk` marks a scan's checks bulk; `CheckCaller.job`
  reads the ambient job. `Lane.Acquire(ct)` is unchanged (interactive). Code that
  constructs a `LaneStatus` must set the new fields.

## 0.10.0-alpha.94 - 2026-10-28

- feat: each lane of a `WorkScheduler` counts its admission (AUTOMATION-682). New
  `Lane.Status()` (`LaneStatus`: `Queued`, `Running`, `Granted`, `Abandoned`, `Waited`,
  `LongestWait`, `Held`), `Scheduler.Status()` (`SchedulerStatus`: `Capacity`, `Running`,
  `Queued`) and their wire forms `LaneStatus.payload` / `SchedulerStatus.payload`.
  `status --repository` gains an `admission` object per session. Waits run from an
  acquisition's enqueue to the hand-over of its slot; `Held` is slot-time. A lane that
  releases a slot it does not hold is now refused (`InvalidOperationException`) instead of
  freeing another lane's slot: a slot is given back by the lane it was granted to.

- **feat!: an old read that lands after a newer answer is refused, dependents included
  (ADR-047).** `FileCheckResult` gains `Upstream: CheckedAgainst option`. `ReadAt` is the
  check pipeline's read sequence, taken before a lookup reads its inputs. `Fingerprint` is
  the source-only upstream (`CheckCache.sourceUpstreamFingerprints`,
  `UpstreamFingerprints.ForSnapshot`). A change batch records each answer it publishes
  (`SnapshotEpoch.Ledger.RecordPublished`). A scan answer that read before such an answer
  and answers another question (other bytes or upstream) is not published, only counted.
  `Ledger.Accepts` takes the `CheckedAgainst`. Code that constructs a `FileCheckResult` must
  set the new field.

- **feat!: a publication is guarded by incarnation, epoch and generation (ADR-046).** A
  scan captures the session's snapshot epoch with its model, and a `FileChecked` that read
  bytes a later change cohort replaced is not published, only counted. A change batch now
  takes its snapshot before it publishes (`SnapshotEpoch.Ledger.Accepts`, `Status`; new
  `SnapshotStatus` with its wire form). `CanonicalProjects` gains incarnation leases (`Lease`, `Registry.Open`,
  `Claim`/`Release` through a lease, `RefusedRetired`): an ended incarnation's late claim
  is refused and holds nothing. `SessionFrames.choiceFor` claims through a lease.
  `DaemonRpcConfig` gains `GetSnapshot`, the `GetDiagnostics` reply a `snapshot` object,
  `status --repository` a `snapshot` per session, and `Daemon.SnapshotStatus()`. Code
  that constructs a `DaemonRpcConfig` must set the new field.

- feat: a session has a snapshot epoch and an immutable manifest (ADR-045). New module
  `SnapshotEpoch`: `SnapshotEpoch`, `Manifest` (repository-relative path to content id,
  with tombstones, and an `Id` over its entries), `Hashed`, and `Ledger`. Each daemon owns
  one ledger, which only its own accepted change cohorts advance: a cohort hashes exactly
  the paths whose content it admitted plus the files its preprocessors rewrote, and the
  epoch moves only when an entry changes. In a repository host each session has its own,
  so a save in one worktree never moves a sibling's epoch. `Daemon.Snapshot()` and
  `Daemon.SnapshotHashed()` read them.

## 0.10.0-alpha.93 - 2026-10-27

- feat: a daemon counts its stale publications (ADR-044). New
  `ProjectModel.Publications` (`Accepted`, `Refused`): `DiscoveryCoordinator.WithCurrent`
  counts each publication it writes against the captured model, and each it refuses
  because a newer model had begun or settled. `Daemon.Publications()` reads them,
  `DaemonRpcConfig` gains `GetPublications`, the `GetDiagnostics` reply gains a
  `publications` object, and `status --repository` gains one per session. New
  `ProjectModelWire.publicationsPayload` and `tryReadPublications`. Code that constructs a
  `DaemonRpcConfig` must set the new field.

- fix: the operation watchdog no longer logs one host suspension twice. Its timer
  started a tick while the previous one was still running. A tick that read the clocks
  before the suspension, but recorded them after a later tick had logged it, rewound
  the previous-tick reading, so the next tick logged the suspension again. Ticks no
  longer overlap: a tick that is due while one is running is skipped.

- **feat!: a repository host says why each project is checked at its own paths.**
  `SessionFrames.choice` now takes a `SessionFrames.Report`, and its session's log names
  the reason once per project and reason: `ReadsItsLocation` (the construct and the file),
  `ReferencesOwnPaths` (the upstream projects that are themselves at their own paths) or
  `NotCanonical` (another worktree checks different content of it under the virtual
  root, and which). Only the first was ever logged, so a measurement could not tell which
  projects a second session bootstrapped again, or why. `PathFrame.FrameChoice` takes a
  third argument, the project files of the upstreams at their own paths: the choice is
  now asked for such a project too, and the snapshot still checks it at its own paths
  whatever it answers. New: `CanonicalProjects.Registry.HoldersOf`, `SessionFrames.Reports`.

- fix: a caller that gives up on a running file check returns at once. A check is one
  producer that its callers lease: the caller that started it and each caller that joined
  it. A caller whose token is cancelled (a cancelled scan, a stopping session) used to wait
  for FCS to finish a check it no longer wanted; it now gives its lease back and returns
  with no answer while the check runs on for any caller still holding one. Nobody leaving
  cancels the check, because FCS is not safe to cancel mid-check (ADR-043). A check that
  finishes after every caller left retires itself, so the registry keeps no typed tree for
  it, and logs "finished with no caller waiting for it".

- feat: a client that falls back from the repository host is recorded. New
  `HostLifecycle.recordFallback path at clientPid fallback` appends a `fellBack` line
  (`Fallback.toJsonLine`: `clientPid`, `hostPid` when known, `reason`, `detail`, `root`)
  to the event log, creating its directory, and returns false instead of raising when it
  cannot. New `FallbackReason` (`HostDidNotStart`, `HostStoppedAnswering`) and `Fallback`.
  A `fellBack` line never marks a host: a log holding only fallbacks, or one after a
  host's stop, no longer makes the next host record `PreviousHostUnclean`.

- **feat!: a scan's measurement record says whether the daemon ran a check-result
  cache.** `ScanMetrics.ScanSample` has a new `CheckCache: bool option` field (breaking for
  record literals), written as `"checkCache": "on" | "off"`. A line without the field, or
  with an unknown value, parses as `None`. The daemon fills it from
  `CheckPipeline.HasCheckCache`.

## 0.10.0-alpha.92 - 2026-10-25

- **fix: FSharp.Compiler.Service and FSharp.Core are pinned exactly** (`[43.12.402]`,
  `[10.1.402]`) instead of floating within `43.*` / `10.1.*`. A fresh restore had started
  resolving FCS 43.12.403 with no source change, while analyzers built on
  FSharp.Analyzers.SDK pin FCS 43.12.402 exactly and fail to load in a host on any other
  FCS. `ToolchainPinTests` keeps every project exact and the CLI bundle equal to the pins.
- **fix!: the heap valve backs off after a firing that reclaimed little.**
  `OperationWatchdog.HeapValveState` has a new `Floor: int64 option` (set it to `None`
  in a literal). New `OperationWatchdog.afterHeapValveFiring state heapBefore heapAfter`
  records `Floor = Some heapAfter` when the firing freed under a tenth of the heap and
  clears it otherwise; `heapValveFires` then also requires the heap above 1.25× the
  floor. `heapValveLogLine` says when a firing reclaimed under 10% and what the valve
  now waits for.

- feat: a repository host keeps a lifecycle record. New `HostLifecycle` module:
  `EventLog` counts attaches by disposition, refusals by kind, session ends by outcome and
  lost answers (`Tally`, `Tally.toJson`). With a path, it appends each event (`HostEvent`)
  as one JSON line to `eventLogPath control` (`host-events.jsonl` in the control
  directory). `Start` records `PreviousHostUnclean` when the last host it can read never
  recorded its stop, and rotates a log past `DefaultMaxBytes` to `<log>.1`. A log that
  cannot be written still counts. `RepositoryHost` takes an optional `events` log. `ListSessions` adds `startedAt`, `footprint` (new
  `RepositoryHost.footprint`: working set, managed heap, GC-committed bytes), `lifecycle`
  and each session's `attachedAt`. `RepositoryHost.run` writes the repository's event log,
  ending it with `hostStopped` (`idle` or `requested`) after every session has ended. New
  `WorktreeSession.AttachedAt` and `SessionRegistry.OnSessionEnded`. Listeners are called
  before `Ended` completes, and one that throws is logged and skipped.

- fix: a repository host shares a project that only NAMES `__SOURCE_DIRECTORY__`,
  `__SOURCE_FILE__` or a `#line` directive in a comment or a string.
  `FrameExclusions.constructIn` used to match the text anywhere, so a doc comment naming
  `__SOURCE_DIRECTORY__`, or a `# 30,204` line inside a triple-quoted string, kept that
  project and every project downstream of it at its own paths, and every further session
  bootstrapped all of them again. On one 24-project repository that was 11 more
  bootstraps per session (35 at two sessions, 57 at four). It now counts only what FCS's
  lexer reads as code: comments and string text are blanked out before the match, and
  inactive `#if` code and interpolation fills still count.

## 0.10.0-alpha.91 - 2026-10-25

- **feat!: `ErrorEntry.Code`.** A ledger entry names the rule that produced it, when its
  producer names one: analyzers set it from `Message.Code`. Every record literal now sets
  it (`Code = None` elsewhere). The task-cache entry format moves to 6, so entries written
  without codes are read as misses once and re-run.
- **feat!: `WaitForRest`, the reader's wait.** New RPC `DaemonRpcTarget.WaitForRest(timeoutMs)`
  (`IpcClient.waitForRest`) and `DaemonRpcConfig.WaitForRest`. It answers `"rest"` once the
  host owns no work, or `"busy: …"` at the bound, and `0` answers at once. Unlike
  `WaitForComplete`, it waits for no test evidence, re-checks nothing and prunes nothing.

- fix: a scan in a daemon that runs no check-result cache (none configured, or
  `cache.scope: "default-workspace"` leaves this checkout out) reads
  `scanning: 20/2553 files (0%), 14m 34s elapsed, check-result cache off`, not
  `cache 0 hit / 0 miss`, which read as a cache that is wired but never consulted.
  Internal: `formatScanStatusWith` takes `CacheTally option`.

## 0.10.0-alpha.90 - 2026-10-24

- **feat!: an idle-exit window can come from `FSHW_IDLE_EXIT_MIN`.** New
  `IdleExit.OverrideEnvVar`, `IdleExit.parseOverride` (`OverrideValue`),
  `IdleExit.resolveIdleExit` (`ResolvedIdleExit`: window, `ThresholdSource` and a warning
  for an unreadable value), `IdleExit.ThresholdSource.describe` and
  `IdleExit.disabledLine`. The override follows the `idleExitMin` rules and beats it;
  unset, the result equals `resolveThreshold`. Breaking: `IdleExitDeps` has a new
  `Source` field, named on the enable line, and `Daemon.DaemonOptions` a new
  `IdleExitSource` (default `ThresholdSource.Auto`).

- feat: `Ctrf.VerdictReport.rows` returns a `Ctrf.ReportRows` (`Rows`, `FailedRows`)
  counted from the report's `tests` array. A crashed xUnit v3 host's partial report lists
  every row it reached beside a summary of zero tests, so `Summary.Total` cannot describe
  it; the row counts can. The summary stays the verdict input.

- fix: memory pressure is detected on macOS, so an idle workspace daemon there quits
  after the 2-min pressure floor instead of holding its memory for the full 30 min. The
  GC's reading is blind on macOS (it reported `MemoryLoadBytes = 0` while the kernel was
  at pressure level 2 with 84 MB free). New `IdleExit.readMemoryPressure` reads the
  kernel's `kern.memorystatus_vm_pressure_level` on macOS (2 or 4 is pressure) and the
  GC's high-load mark elsewhere; the daemon's idle-exit and the disconnect pressure note
  now use it. New `IdleExit.readKernelPressureLevel` and the pure `IdleExit.pressureFrom`.
  `readGcPressure` is unchanged.

- fix: a CTRF report from a crashed test host is read with as many failures as its rows
  mark failed. xUnit v3 takes the summary counters only from the assembly-finished
  message, which a crashed host never sends, so such a report listed thousands of failed
  rows under a summary of zero failures. `Ctrf.trySummary` and `Ctrf.tryVerdictReport`
  now raise `Failed` to the failed-row count and never lower it. `Total` and `Passed` are
  left as written, so a crashed host's partial rows are still not read as a complete run.

- perf: `CacheInputs.usedSignaturesHash` remembers its answer against the check results
  it describes, so the analyzers and lint plugins keying one `FileChecked` event walk its
  symbol uses once, not once each. A different repository root or project is computed
  afresh.

- feat: `CacheInputs.configChainCandidates` lists every walk-up config candidate,
  absent ones included, so a caller can tell a created config from an unseen one.
  `configChainInputs` is now its present subset (unchanged output).

## 0.10.0-alpha.89 - 2026-10-19

- feat(rules): FSHW-WALK-001 bans walks that can follow a directory symlink

## 0.10.0-alpha.88 - 2026-10-18

- fix: an unreadable directory that a `dir/` exclude names is no longer a hole in the tree
  hash or the test-evidence key. The hole was matched as a bare path, which reads as a file,
  so the directory-only pattern missed the very directory it names (a directory below it
  was matched). New `PathFilter.isExcludedDirectory` asks the patterns in directory form,
  as `GitIgnores` does, so `vendor/*` still excludes what is inside `vendor`, not `vendor`.

## 0.10.0-alpha.87 - 2026-10-18

- fix: the test-evidence store keeps each entry's coverage report gzip-compressed (schema
  `fshw-test-evidence-v2`, field `coverage.gzip`). On one repository's full suite a project's
  32.5 MB Cobertura report compressed to 1.7 MB. Its entry had been 57 MB on disk: the report,
  plus about 20 MB of JSON escapes for it. One tree's entries were about 245 MB against the 512 MB budget, so every
  full run evicted the previous tree's evidence. Entries of the old schema are a miss and
  are quarantined, as any unknown schema is. A blob that is not a gzip stream is read as
  corrupt.

- fix: a test-evidence key leaves out exactly the files the verdict tree hash leaves out.
  A closure project's directory under a discovery root is read off the snapshot rather than
  walked a second time, and one outside every root is walked under the same `exclude`, so
  closure, shared and other-project inputs together are the tree hash's own entries. An
  excluded generated file under a project directory (Fable's `project_cracked.json`,
  which embeds the checkout's absolute path) used to give every checkout of one commit its
  own key, so no green was ever reused across checkouts. `TestEvidenceKey.Snapshot` gains
  `Roots` and `ExcludePatterns`, and `Version` is `test-evidence-v3`, so entries
  keyed the old way are never matched.

- **fix!: a preprocessor pass that could not process some files is a Failed status.**
  `PreprocessResult` gains `Failures: (string * string) list` (file, reason), so code
  that builds one must supply it (`Failures = []` for a pass that processed everything).
  The host fails the pass naming each file repository-relative, still applying its
  rewrites, and `PreprocessorsRun.Failures` collects them for `fshw format`.

- style: `PluginHost.create` is a function in a `PluginHost` module instead of a static member of the type. F# call sites read the same; code that reached the static member by reflection or from C# must use the module function.
- **style!: `DepsFreshness.pluginName` is `DepsFreshness.PluginName` and `ErrorLedger.reporterFailurePlugin` is `ErrorLedger.ReporterFailurePlugin`**: `[<Literal>]` values are PascalCase (FSharpLint `literalNames`).

## 0.10.0-alpha.86 - 2026-10-18

- **fix!: a run a CLI invocation asked for through a command is no longer cancelled as
  client-less while that invocation is still waiting for it. `DaemonRpcConfig` gains
  `InvocationReleased: string -> CancellationToken`**, so code that builds the config must
  supply it (`RunClaim.releasedFor repoRoot` in the daemon; a token that never fires holds
  the work for the daemon). A command request held the intents it enqueued by its own
  connection alone, and a CLI closes that connection as soon as the reply arrives, then
  waits on other connections. So `set-scope owed`, which replies once the owed run is
  queued, released its only lease within milliseconds. The run it launched was cancelled
  at its next cancellation point ("every client that wanted it has gone"), and the check
  ended with no verdict while its client was still waiting. The new
  `RunCommandFor(name, argsJson, invocationId)` RPC (`IpcClient.runCommandFor`) holds what
  the command enqueues by its connection and by that invocation's run claim, so it is
  withdrawn or cancelled only once both have gone. `RunCommand`, which names no
  invocation, is unchanged.

## 0.10.0-alpha.85 - 2026-10-18

- fix: registry shutdown escalates a tracked child whose kill does not return, the same way a
  run's own teardown does, instead of only recording it as LEAKED. The escalation goes through
  the child (`IOwnedChild.Escalate`), against the pid and start time recorded when the child
  was launched, never a name: SIGTERM, then SIGKILL, to every member still running and still
  ours. A tree escalation saw leave is not booked as leaked. Each member it left running, or
  could not prove ours or gone, is logged at ERROR and booked as leaked under its own pid. A
  child with no recorded identity is still booked as leaked without a signal, and a kill that
  returns never escalates. The escalations run side by side under one bounded wait.

## 0.10.0-alpha.84 - 2026-10-17

- fix: the toolchain identity every task-cache key is scoped to is the version line
  `dotnet --version` printed, not everything it printed. Its stdout and stderr arrive merged,
  and a `dotnet` child sometimes writes a diagnostic of its own beside the version
  (`CNamedPipe::Write - Writing message to named pipe failed.: Bad file descriptor` on GitHub
  Linux runners). A repository host asks again under each session's environment, so when one
  ask printed the line and the other did not, a per-worktree daemon and a hosted session keyed
  the same tree under the same SDK differently, and every task-cache entry missed across modes.
  Output with no version line in it is still kept whole.

- fix!: a daemon no longer crashes its process when a vanished-root, idle-exit or
  plugin-wedge tick runs across teardown. Disposing `System.Threading.Timer` does not wait
  for a tick already running, so a tick could cancel the daemon's `CancellationTokenSource`
  after its owner had disposed it; the `ObjectDisposedException` was thrown on a timer
  thread, where nothing caught it (the idle-exit and wedge ticks caught and logged it).
  These timers now return once no tick is running and none will start, so the owner may
  then dispose what their shutdown action uses.
  - Breaking: `IdleExit.createTimer` returns `IDisposable` instead of `Timer`.
  - New: `IdleExit.createTimerWith` (an explicit tick period).

- fix: a process tree whose kill does not return within the teardown budget is escalated
  instead of only being recorded as LEAKED. SIGTERM, then SIGKILL, goes to the root and to the
  descendants the process table links to it, each followed by a bounded liveness poll.
  Ownership is checked by pid and start time, both recorded when the child is launched: a pid
  that now belongs to another process is never signalled, and neither is a process whose start
  time cannot be read. A zombie counts as exited. A tree that is gone reports `Killed` and is
  not booked as leaked. Each member still running after SIGKILL, or whose ownership or state
  cannot be established, is logged at ERROR and booked as leaked under its own pid with the
  reason, and the outcome stays `KillTimedOut`. A kill that returns never escalates. Registry
  shutdown still names leaked trees and still does not chase their pids.

## 0.10.0-alpha.83 - 2026-10-17

- feat!: the test-evidence key covers the environment the daemon started with. A tests
  entry's `evidence.env` names variables whose values join the key as digests (an unset
  variable differs from an empty one); no value is stored or logged. Each declared
  `evidence.envFiles` file is now keyed both as it is on disk and as it was when the daemon
  started, so a daemon started before an edit to the file, which still runs its tests with the
  old values, no longer matches evidence from one started after it. `TestEvidenceKey.Version`
  is now `test-evidence-v2`, so no earlier entry matches.
  - New: `TestEvidenceKey.LoadedEnvironment` (captured once when the daemon wires evidence,
    with `capture`, `ofProcess`, `digestOf` and `describe`), `Config.Env`, `Inputs.Env`,
    `Inputs.EnvFilesLoaded` and `Request.Loaded`; key labels `env` and `envFilesLoaded`.
    A declaration the capture does not hold makes no key.

## 0.10.0-alpha.82 - 2026-10-17

- fix: a directory or glob named in `verdictInputs` or `evidence.extra` resolves to the files
  the repository's `.gitignore` files leave in, instead of everything under it. A publish
  directory, a restore cache or a metrics log under a listed directory moved the tree hash and
  the test-evidence key on every write, so evidence reuse missed with no test input changed,
  and every key computation hashed the build output. Ignore rules are read from the
  `.gitignore` files in the tree, root and nested, the way git reads them: deeper and later
  rules win, negation re-includes, and nothing under an ignored directory is walked.
  `.git/info/exclude` and global excludes are not read, so the answer is the same for every
  clone and for a repository jj manages without git. A declared file, or a declared directory
  that is itself ignored, is still taken as named.
  - New: `PathFilter.GitIgnores` (the matcher), `SafeWalk.enumerateEntriesPruning` and
    `SafeWalk.bestEffortFilePathsPruning` (a walk that prunes by predicate rather than by
    directory name).

## 0.10.0-alpha.81 - 2026-10-17

- fix!: the WEDGED, DEAD and OVERRAN wait failures name the log their lines were actually
  written to, instead of a hard-coded `logs/daemon.log` that ignored a configured `logDir` and
  did not exist for in-process hosts. `Logging.LogSink` gains `File: string option`, read back
  by the new `Logging.logPointer ()` (`stderr above` when no file holds the lines). New sinks:
  `teeSink` (stderr and a file) and `stderrInto` (stderr a launcher redirected into a file).
- fix!: every other sentence that sent a reader to the log names `Logging.logPointer ()` too: the
  total discovery failure, the scan-model-kept-changing failure, the operation watchdog's
  recovery action (`OperationWatchdog.RecoveryAction` is now `recoveryAction ()`) and heap-valve
  report, and the project-loading-failed prose. `ProjectModel.describeUnavailable` and
  `ProjectModel.failure` take the log to name as their first argument.

## 0.10.0-alpha.80 - 2026-10-17

- fix: overlapping project evaluations no longer strand the process in a deleted directory

## 0.10.0-alpha.79 - 2026-10-16

- fix!: a file's `#nowarn` no longer silences a genuine compiler error. The real compiler's
  `#nowarn` silences warnings, including those `--warnaserror` promotes, and never an error
  in its own right. fshw dropped any Error-severity diagnostic whose code a `#nowarn` named,
  so `#nowarn "1"` above an FS0001 type mismatch read as clean in the ledger, TestPrune's
  cache-poisoning gate and the evidence receipt, while `dotnet build` failed. An Error is
  now silenced by `#nowarn` only when the file's compiler flags promote its code
  (`--warnaserror[+]`, `--warnaserror[+]:N`, less `--warnaserror-:N`). Configured
  `fcsSuppressedCodes` still apply at any severity.
  - Known gap, pinned by a test: under a global `--warnaserror+` (`<TreatWarningsAsErrors>`),
    FCS does not say whether an Error was promoted, so a genuine error whose own code the file
    names in `#nowarn` is still silenced. The real compiler fails that build.
  - **BREAKING**: `FcsSuppression.blockingErrors` takes a `Suppression` (built by
    `Suppression.forFile`, or `FileCheckResult.suppression` for a check result) in place of
    the configured codes and source. `allSuppressedCodes` is removed: a set of codes cannot
    say whether an Error is silenced. `FcsDiagnosticFilter.classifyDiagnostic` takes whether
    the diagnostic is suppressed (`Suppression.silences`) in place of a code set and the
    error number.

- **feat: a box-wide, content-addressed store of test greens** (`TestEvidenceKey`,
  `TestEvidenceStore`), beside the shared task store under
  `$FSHW_CACHE_HOME/cache/evidence/<repository>/v1/`. A key names the toolchain, the
  project's test configuration, the options, resolved packages and every file of each
  project in its `ProjectReference` closure, every verified file under no project
  directory, and — unless the project opts into `"reads": "closure"` — every verified
  file under the other projects; each input is a labelled digest, so a miss names what
  moved. Entries are written to a temp file and renamed, carry a checksum, and expire
  after 72 hours; a torn, corrupt or unknown-schema entry is a miss and is moved to
  `quarantine/`, and the store keeps at most 512 MB, logging each eviction.
- fix: the per-project compile-input identities a daemon publishes name in-repository
  paths relatively, so two checkouts holding the same compile inputs publish the same
  identity. Within one checkout nothing changes.

## 0.10.0-alpha.78 - 2026-10-16

- fix: the analysis evidence a receipt is graded from no longer refuses a green over an
  error whose code the file's own `#nowarn` (or the configured `fcsSuppressedCodes`)
  silences. The ledger and TestPrune's cache-poisoning gate already applied that filter;
  the evidence read raw Error severity. Under `--warnaserror`, FCS reports a suppressed
  code at Error severity when a change batch re-checks a file downstream of an edit, but
  not on a cold scan, so a green scan turned red after an edit.
  - **BREAKING**: `FcsDiagnosticFilter.parseNowarnCodes` and `allSuppressedCodes` moved
    to the new `FcsSuppression` module, beside `blockingErrors`, the one filter every
    reader of a check's diagnostics now goes through.
  - **BREAKING**: `IFileReplayState.Replayed` takes the host's configured suppressed
    codes as its first argument. A state that does not grade diagnostics ignores it.

## 0.10.0-alpha.77 - 2026-10-16

- deps: pin `MessagePack` 2.5.303. `StreamJsonRpc` 2.25.29, still the latest, floors it at
  2.5.302, which GHSA-qhrr-8q5h-9q3h (2026-10-15) affects, so every restore failed under
  `NU1902`. 2.5.303 is the patched release on the 2.x line StreamJsonRpc targets, so consumers
  are not pushed onto the 3.x rewrite. FsHotWatch never executes MessagePack: its IPC uses
  StreamJsonRpc's JSON formatter. The pin goes once a StreamJsonRpc release floors
  MessagePack at 2.5.303 or higher.
- perf: a comment, whitespace or body edit no longer re-checks every later file of its
  project and every file of every project downstream of it. Each check now records its
  file's API signature: every declaration at every accessibility, with attributes and
  their arguments, literal values, union cases, fields, members, generic constraints,
  extension members and XML docs, but no bodies, comments or positions. A file with an
  `inline` member, an `assembly:` attribute or a type error has no signature, and its
  content stands in for it.
  - A change batch now checks the changed files first, then re-checks the later files and
    dependent projects only when a changed file's signature moved.
  - The check-result cache also keys a file by the signatures of the files before it, so
    a rescan after such an edit serves those files from the cache.
  - Measured on the delivery fixture (three files in one project, one in a dependent
    project, cache on): a comment or body edit to the first file went from 4 FCS checks
    and 4 `FileChecked` deliveries per plugin to 1 and 1. The rescan after it starts no
    check, before and after. A signature edit still re-checks all four.
  - A batch that changes files in two projects now re-checks every file of a project
    downstream of a moved one. Before, only the files after its own changed file were
    re-checked.
- feat: the `ScanStatus` answer for a running scan says how long the scan has run and what
  the check-result cache has done for it: `scanning: 120/800 files (15%), 6m 12s elapsed,
  cache 0 hit / 120 miss`. While discovery has registered no file yet it reads
  `scanning: discovering projects, 12s elapsed` instead of `0/0 files (0%)`. The
  `scanning:` prefix is unchanged. Each per-file progress update used to overwrite the
  scan's start time with its own timestamp; the start now holds for the whole scan.
- fix: `CheckPipeline.CheckFileWithOptions` no longer checks an MSBuild-generated compile
  item (a path under `obj/` or `bin/`, such as `obj/Debug/net10.0/X.AssemblyInfo.fs`) on
  its own. It returns `None`, as `CheckFile` already did. A source edit re-checks the
  files of every dependent project, and that list included those generated items. In a
  workspace that had not been built yet, each one logged
  `Failed to check …: Unable to find file …` as an error.
- fix: a started check that ends cancelled is logged at info, and the line names what
  cancelled it and what that does to the verdict. There are three cases: cancelled by the
  caller (`scan`, `change batch`, …), gave way to a newer check, or superseded by a newer
  check of a different snapshot. It used to be logged as an error reading
  `Failed to check <file>: The operation was canceled.`

- **fix!: a test run a client's check set off is cancelled, and its test hosts reaped,
  once every client that wanted it has gone. `DaemonRpcConfig.RequestScan` now takes the
  requesting invocation (`string option`)**, so code that builds the config must accept
  it. A check's scan used to dispatch its work as the daemon's own, so after the client
  disconnected or passed its deadline the daemon kept folding the scan and launching
  test batches for over an hour, holding gigabytes and test hosts nobody would read. The
  new `ScanFor(invocationId)` RPC holds the scan through that invocation's run claim
  under `.fshw/in-flight/`; the claim is released when its file is removed or its
  process is provably gone, never by time. What the scan dispatches, the runs launched
  from those events, their result folds and the events those folds emit stay held by the
  same clients, so a cooperative-safe run downstream is cancelled when the last of them
  goes. A run another live client or the daemon itself (the watcher, `fshw scan`, a scan
  with no claim, a claim from another host) still wants keeps running. The scan's own
  checks and folds, and builds, still run to completion: they are the warm state the
  next check reuses.
- feat: `RunClaim` moves into core as the public `FsHotWatch.RunClaim` module, so the
  daemon reads the claims the CLI writes. `PluginWork.onAbandon` declares the fold a
  cancelled cooperative-safe run delivers in place of its result, so a plugin can close
  what the run opened; undeclared, an abandoned run folds nothing, as before.
  `PluginWork.abandonFoldOf` reads back the fold `onAbandon` declared for a run.
  `IpcClient.scanFor` sends `ScanFor`.
- fix: `check` no longer waits out its full hour-long bound on a green tree when no test
  or analysis plugin is configured (for example `{ "lint": true }` with a build and no
  tests). `BuildPlugin`'s state can hold a completed build failure, and that alone counted
  as offering evidence. So the host owed a receipt for the current model that only a test
  run or TestPrune's analysis seal can mint, and a passing build mints none. The verdict
  wait sat with every plugin at rest and idle CPU, and named what it was waiting for only
  at debug level. `HostSnapshot.OffersEvidence` now counts only receipt minters. A
  completed build failure still ends the wait on a host that does owe one, and a
  build-only host serves no `modelReceipts`, as for any host that mints none.
- test: a daemon rescan of an unchanged tree starts no check when the check-result
  cache is on. That still holds after a referenced output is rewritten with its own
  bytes, as a no-op rebuild does. Only the file that types against an output whose
  bytes changed is checked again. With the cache off, every file is asked again, but
  the byte-identical rewrite still costs the checker no new import of its references.
  Measured on this repository with the cache off: an unchanged rescan re-asks all 352
  files in 5.7 s (cold 20.6 s) with no new import. With the cache on it asks none, in
  0.3 s.

## 0.10.0-alpha.76 - 2026-10-16

- feat: `DotnetToolchain` is a new public module, added with the toolchain-scoped task
  cache below. `DotnetToolchain.identity repoRoot` gives the toolchain identity a task
  key is scoped to; `DotnetToolchain.describe` formats one from a `dotnet --version`
  answer, a DOTNET_ROOT and a `global.json`'s content; `DotnetToolchain.tryFindGlobalJson`
  finds the `global.json` that selects a directory's SDK. `TaskCache.ToolchainScopedTaskCache`
  is new and public as well.
- fix: the toolchain a task key is scoped to is resolved in the environment the
  `dotnet --version` child actually runs in. Inside a repository host's session that is
  the session's environment, which replaces the process's wholesale, but the answer was
  memoized per process by `global.json` alone. A session whose PATH has no `dotnet`
  therefore fixed "dotnet: not found" as the identity of every later checkout without a
  `global.json`, in or out of a session. `DotnetToolchain.Resolver` now keys its answers
  by the session environment as well, and takes DOTNET_ROOT from it.
- fix: the daemon no longer stalls in a scan whose checks finish faster than the thread
  pool adds threads. Each check emits its file while holding the discovery lock, and the
  work store used to publish every change from a pool thread. With every pool thread held
  by a check waiting for that lock, the emit waited for a pool thread that each newly
  added thread was given to another waiting check instead. A caller that waits for its
  change synchronously now publishes the queue itself when no writer is running; a change
  posted asynchronously is still published on the pool. `Store.PendingChanges` counts the
  changes queued behind the one being published, as before.
- fix: a `RunExclusiveShared` run whose work returned but whose process scope could not
  establish that its children ended (a kill that did not return in time) no longer
  releases the shared resource as `Invalid "<plugin> shared work faulted"` and drops its
  fold. That invalidity was sticky: nothing that runs under the lease could earn it back,
  so every later claimant was refused until the daemon restarted. The run now folds the
  plugin's own failure message, and the plugin's classifier decides what the resource
  carries forward, as it already did for a failure of the work itself.
- fix: a scan restores the projects whose dependencies are stale before it loads their
  model, not tier by tier while it checks. Each restore used to rewrite an assets file the
  model had just been loaded from, so a cold scan of a stale tree replaced its model once
  per restored project, cancelled the checks in flight and started them again (about two
  check starts per file). The deps gate now runs over the projects in the discovery roots
  and in the current model first. A project the discovery first reaches outside the roots
  is restored after that discovery and the model loaded once more, still before any check.
  A restore that fails before discovery is reported with its output, as before.
- fix: the task cache no longer replays a verdict earned under a different .NET SDK.
  A build that failed with "A compatible .NET SDK was not found" was replayed as
  `(cached)` after PATH and DOTNET_ROOT were fixed, because no task key named the SDK.
  The daemon now wraps its task store in `TaskCache.ToolchainScopedTaskCache`, which
  scopes every key to `DotnetToolchain.identity`: the version `dotnet --version`
  resolves in the repository, DOTNET_ROOT, and the selecting `global.json`. It runs
  `dotnet --version` once per process for each `global.json` it sees, never once per
  task. A miss for this reason reads `inputs-changed:dotnet-toolchain`. Entries
  written by earlier builds miss once, then are rewritten.

## 0.10.0-alpha.75 - 2026-10-15

- fix!: the check-result cache key names three inputs it used to trust by path. The
  first is the checker build that computed the result: `CheckCache.toolchainIdentity`,
  the module version ids of FCS, FSharp.Core and fshw. `makeCacheKeyWith` takes it as a
  new second argument. The second is the stamp of each non-F# (IL or PE) project
  reference. The third is the stamp of each `-r:` assembly outside the repository
  (`fileStampText`: length and last-write time, one stat, no read), so a sibling
  repository's DLL rebuilt in place no longer replays results typed against its
  previous build. `upstreamFingerprintsWith` / `upstreamFingerprintWith` take the
  stamp reader.
- feat!: the check-result cache says what it did, once per scan. A line such as
  `check-result cache: 2110 hits, 318 misses — 318 output moved; outputs whose bytes
  moved: ${repo}/src/Lib/bin/Lib.dll ×318; stored 318` gives the misses by reason (no
  entry, output moved, parse-only, unreadable) and names the referenced outputs whose
  bytes moved. `ScanMetrics.ScanSample` gains `CacheHits` and `CacheMisses`
  (`cacheHits`/`cacheMisses` in `scan-metrics.jsonl`; absent in older lines reads as 0).
  New `CheckCacheTally` module; `CheckPipeline.lookupCachedFullCheck` returns the miss
  reason.

- fix!: a diagnostic that names a referenced assembly read from the import store names
  it by the worktree path it was given as (`lib/Foo.dll`), not by its store path.
  `FileCheckResult` gains `Placed` (each store path a check read, and the worktree path
  it stands for), and `FileCheckResult.textToReal` renders a check's text for the
  worktree: virtual paths made real, then placed references named by their own paths.
  The FCS diagnostics the daemon reports and the analyzers' messages both go through it.

- feat: every `scan-metrics.jsonl` record carries `fcsBootstrapStarts` and
  `fcsBootstrapProjects`, the project bootstraps the checker has computed and the
  distinct projects they were for (`FcsBootstraps`). A bootstrap is an import graph of
  a project's references, so more starts than projects with no edit between them is a
  project imported twice; in a repository host the count is the shared checker's. Each
  start is also logged at debug. Records written before these fields parse with both at
  zero.

- feat: `ImportStore.Store` keeps a repository's referenced assemblies by content: one
  path per SHA-256 of a dll's bytes, under the dll's own file name, with a write time
  derived from the hash. FCS identifies a referenced assembly by path and write time, so
  equal bytes in two worktrees become one assembly to it, and different bytes never
  can. Entries are written through a verified temporary file and an atomic rename; one
  whose bytes no longer match is replaced, never served. `PlaceReference` leaves a type
  provider where it is. `RepositoryIdentity.repositoryImportStoreDir` is the store's
  directory in the repository's shared cache.
- feat!: a hosted session reads each in-repository reference that is not a project's
  output from where its host places it (`DaemonHosting.hostedWithImports`,
  `HostingSeams.Imports`, `CheckPipeline`'s `imports`). Two sessions under one virtual
  root holding the same vendored dll then hold one import of it. `Hosting.Hosted` gains
  the placement, and `ProjectSnapshots.buildFramedWith` takes a `ReferencePlacement`
  (`ProjectSnapshots.inPlace` reads every reference where it is). A standalone daemon
  reads every reference where it is, as before.
- feat: `WorkScheduler.parallelWithin bound jobs` runs a fan-out with at most `bound`
  jobs started and unfinished at once, results in input order. The daemon's change
  batch and cold-scan tiers now fan out through it, bounded by the pipeline's admission
  slots. Before, they started a check for every file of a tier at once, so a 2,000-file
  tier put 2,000 checks in flight, each holding its closure and a scheduler waiter. Now
  the rest wait unstarted until a running check finishes. A source-guard test fails on
  any unbounded `Async.Parallel` in the core library.
- test: two repository-host sessions that share a project's check through the virtual
  root keep the shared work when one of them cancels. The surviving session gets the
  full answer, and the cancelling session's next check is served that same answer.

## 0.10.0-alpha.74 - 2026-10-15

- feat: `ProcessHelper.runProcessToStopping` streams a child's output like
  `runProcessTo`. When the child overruns, it first asks the process tree to stop as a
  `TreeStop` says: the signal (`StopSignal.Interrupt` = SIGINT or
  `StopSignal.Terminate` = SIGTERM), the order and a grace period. Then it kills what
  is left. It returns the `TreeTeardown` with what was signalled, what exited and what
  survived. `TreeInterrupt.Signal` names the signal sent.
- feat: `StopOrder.DeepestFirst` (`stopDeepestFirst`) signals only the deepest live
  members of the tree. Each parent is left to exit on its own once its children are
  gone, and is signalled itself only if it is still running `DeepestFirstStep` (5s)
  later. `StopOrder.WholeTree` signals every member at once, as a build's SIGINT
  always has.

## 0.10.0-alpha.73 - 2026-10-14

- fix: `Snapshot.IsSettling` (and so `CommandReadCtx.IsSettling`) turns false once a
  run's result fold publishes its state, not when the fold settles. Finalization, which
  resolves command replies, runs between the two, so a client reading `test-scope` or
  `test-results` right after a `run-tests` reply could be told `settling` while the
  state already held the run it asked for.

- fix!: a peer that hangs up mid-frame on the repository endpoint is an ordinary,
  named outcome instead of an exception. `FrameError.HungUp` is a read or write that
  failed because the other end closed or reset the connection; `RepositoryIpc.writeFrame`
  now returns `Task<Result<unit, FrameError>>`, and `readFrame` returns `HungUp` where it
  raised. The client side reports `ExchangeError` (`Unreachable`, `NoReply`,
  `UnreadableReply`, `Refused`, with `ExchangeError.describe`): `RepositoryIpc.attach` and
  `invoke` return `Async<Result<string, ExchangeError>>` (an `invoke` RPC's own failures
  still raise), and `exchangeException` turns an `ExchangeError` into the exception the
  daemon RPC surface raises. A host whose client hangs up before its preamble answer
  logs it and closes the connection. Breaking: `writeFrame`, `attach` and `invoke`
  change their return types.

- fix: a shared run whose executor fails to start hands the shared resource back in the
  state it was handed. It used to release `Invalid "<plugin> shared work failed to start"`
  without consulting the plugin's classifier, and a queued waiter that failed to start
  handed `Invalid "shared waiter failed to start"` to the next one, so every later
  claimant of `build-artifacts` was refused with the build named as the cause until a
  build released `Ready`. The run's failure is still reported and its failure message
  still folds; only the resource state is left as it was. A run that started and judged
  the resource unusable still releases `Invalid`.

- fix: declared bounded work is named where a wait reads it. `PluginWorkOwner.HostSnapshot`
  gains `OverranOperations` (bounded operations still live whose deadline recorded a
  failure). The wedge for a stalled plugin holding one names it as the work that OVERRAN
  (`<plugin>: <label> <elapsed> of <bound>`) instead of a stuck inflight count. A wait's
  timeout and its `[wait]` line name each owner's in-flight bounded work. That line is at
  Info while declared work is in flight. Every wedge is logged before it is raised.

## 0.10.0-alpha.72 - 2026-10-13

- feat: `PluginFramework.IFileReplayState` is public (it was internal, in `Events`). A
  plugin state that keeps per-file results implements it so a task-cache hit on
  `FileChecked`, which skips `Update`, still records the file. A completed replay hands
  over `Ok findings`: the entries the cached run left in the plugin's ledger for the file,
  empty when it cleared them (`TaskCache.findingsFor`, also new).
- feat!: `CommandReadCtx.IsSettling key`: a finished run's result fold holds `key` and
  has not committed, so the state an observation reads is still the previous run's.
  `IsRunning` stays false through that window. Backed by
  `PluginWorkOwner.Snapshot.IsSettling`. Breaking: a hand-built `CommandReadCtx` must set
  the field (`PluginCommand.readContext` sets it to `fun _ -> false`).

## 0.10.0-alpha.71 - 2026-10-13

- fix: a scan's progress advances per file. `runChecksWithRetry` emits each result as
  its check returns instead of after the whole tier's round, so a one-tier scan no longer
  reports `scanning: 0/N files (0%)` until it completes. `emit` is now called
  concurrently and must serialise itself.
- feat!: `WorkScheduler`: a fixed number of slots shared by `Lane`s. A freed slot goes to
  the next lane with a waiter, in turn, so a lane with fifty queued jobs and a lane with
  one are served alternately; within a lane, jobs keep arrival order. A waiter whose
  token is cancelled leaves the queue holding nothing. `CheckPipeline` takes an optional
  `admission` lane and admits its checks through it (alone, it builds its own scheduler
  of `maxConcurrentChecks` slots, as before). A repository host's sessions now check
  through one scheduler of `Environment.ProcessorCount` slots: before, each session had
  its own bound of that size, so N sessions could run N times as many checks on the
  shared checker, and a session's queue (a cold scan, a full confirm) was served in
  arrival order ahead of a later check from another session. Breaking:
  `DaemonHosting.hostedBy` and `hostedUnderFrames` take the host's scheduler as a last
  argument, `Hosting.Hosted` carries it, and `HostingSeams` has a `Checks` seam.
- fix: two `check` clients on one cold daemon run one full scan, not two. A scan request
  that arrives while a scan is already checking the tree is answered by that scan when
  the tree is still exactly what it checked: the same project files and model, every
  registered source with the text it checked, and every in-repository reference with the
  bytes it typed against, all re-read from disk. Any difference runs a real scan, as
  does every request that arrives after the scan finished. A `WaitForScan` waiter bound
  to a request answered by an earlier scan resolves when the request settles.
- feat: `CacheInputs.usedSignaturesHash` hashes the public shape of every symbol a file's
  type check resolved outside the file: upstream signatures and the declarations of the
  repository types they name (kind, fields, union cases, base types, attributes), never a
  body, a position or a path. Symbols from outside the repository contribute their name and
  their assembly's qualified name. It returns `None` when FCS cannot describe them.
  `CacheInputs.usedShapes` returns the text it hashes.
- fix: `CheckCache.FileContentHasher` remembers a hash by `FileStamp.Stamp` (the file's
  id on its volume and its status-change time) in place of (last-write time, length), so
  a same-length replacement with its last-write time restored is hashed again. A file
  changed within `FileContentHasher.RacyWindow` (2 s) of the read is not remembered.
  `FileContentHasher` takes an optional clock (`unit -> DateTime`).
- feat: `FileStamp`: a file's id and status-change time, from `getattrlist(2)` on macOS
  and `statx(2)` on Linux (`read`, `ValueNone` elsewhere or where the call fails).

## 0.10.0-alpha.70 - 2026-10-08

- feat: `RepositoryHost.runObserved` is `run` that hands the caller the host's
  `SessionRegistry` once it exists, so a signal handler can reach every live session.

## 0.10.0-alpha.69 - 2026-10-06

- fix: a spawned child's launch deadline and overall timeout count the host's awake time.
  They counted the wall clock, so a host that slept through a run (a closed laptop lid)
  killed the child on wake: a 900 s test-host timeout fired after about 339 s awake.
  `ProcessHelper.launchWatchdogLoopWith` takes a `HostClock.Clock` in place of
  `now: unit -> DateTime`. **BREAKING** (F# API).
- feat: logging. A spawned child during whose run the host was suspended for 5 s or more
  logs `host was suspended ~Ns while <command> ran`, with the wall and awake times.
- feat: logging. `OperationWatchdog.Watchdog` logs `host was suspended ~Ns since the
  previous watchdog tick` on the first tick after the host wakes. It takes an optional
  `awake` clock, `HostClock.system.AwakeNow` by default.
- feat: `HostClock`: wall and awake time read together (`Clock`, `Reading`, `system`),
  how long the host was suspended between two readings (`suspendedBetween`), and the log
  line for it (`suspensionLine`). Awake time is `Stopwatch`'s timestamp, which stops
  while the host is suspended on macOS and Linux.

## 0.10.0-alpha.68 - 2026-10-06

- fix: `ProcessRegistry.Registry.KillAll` waits, bounded by the teardown budget, for a
  launch between its spawn and its admission to be refused and reaped before it returns.
  It used to return first, so a caller that exited next (a signalled `check`) could end
  the process while that child still ran, and the child outlived it.

## 0.10.0-alpha.67 - 2026-10-06

- fix: `Ctrf.tidyRunsDir` keeps every run `.fshw/verdict.json` names (`runId`,
  `runs[].runId`, `outcome.baseline.runId`), however old.
- feat: `FsHwPaths.verdictFile`, the verdict's path.

- feat: logging. `DaemonRpcTarget.ScanStatus` logs an answer that reports a scan in
  progress at Info, with how long it took to answer. An idle or finished scan is not logged.

## 0.10.0-alpha.66 - 2026-10-05

- fix: a coalesced FSEvents rescan (MustScanSubDirs) no longer reports files last written
  more than 2 s before the native stream started. A build right after a cold scan could
  make FSEvents coalesce into a must-scan of the root, and the empty content ledger
  reported every source under the discovery roots as created. Per-file events and files
  written since the start are reported as before; a never-seen file given an old time
  (`cp -p`, `tar -x`) is missed by a rescan until its next write. The `MustScanSubDirs`
  log line is now `info` and names the event's flags.

- fix!: the daemon logs ONE `check-result cache:` line at startup. A checkout that
  `cache.scope: "default-workspace"` leaves out logged the scope's "OFF in this checkout" line
  and then the generic "OFF — … (`"cache": "memory"` … enables it)", whose advice does not
  apply there. A running cache's line now also names its scope. **BREAKING** (F# API):
  `DaemonOptions.CacheBackend` and `CacheKeyProvider` are replaced by
  `CheckCache: CheckCacheSetup` (`Off`, `OffInThisCheckout of scope`,
  `On of backend * keyProvider * scope`; `CheckCacheSetup.components` gives the backend and key
  provider a setup runs), and `describeCheckCache` takes a `CheckCacheSetup`.

- fix: an accounted teardown (`runProcessAccounted`) reads the process table within the
  10 s teardown budget, the bound its kill already has, instead of 3 s. On a loaded box `ps`
  could miss 3 s, and the overrun report then said the tree it killed was unknown.

## 0.10.0-alpha.65 - 2026-10-05

- fix!: a kept receipt keeps its run's evidence, and a verdict reads both from one reply

## 0.10.0-alpha.64 - 2026-10-05

- feat: `RepositoryIdentity.isCheckoutRoot` says whether a directory is a checkout root,
  reading `.git` with the same code as `resolveWorktree`.
- fix: `resolveWorktree` keeps a trailing space in a `.git` file's `gitdir:` path, as git does.
  It trimmed the line, so such a worktree resolved as a dangling pointer.
- docs: the check cache's fingerprint comment no longer claims FCS types a file against
  its references' in-memory sources. It types against a reference's on-disk DLL whenever
  that DLL is at least as new as the sources (`ComputeAssemblyData`), which is why each
  entry guards the DLL's bytes (ADR-037).
- fix: a cold daemon no longer replaces its project model in its first scan because of a
  project the loader reached outside the discovery roots (a `.sln` naming
  `packages/analyzers/X.fsproj`, say). Nothing had observed that project's
  `obj/project.assets.json` before the scan asked about it, so bytes restored long before the
  daemon started read as "a restore changed the package graph": the scan cancelled its
  checks in flight, re-discovered, and checked the tree twice. After a discovery, the assets
  file of each project it registered without a prior read is now recorded when its last write
  predates the discovery (by more than a 2s file-clock margin). One written after the
  discovery began still replaces the model.
- fix: the project-file fingerprint that decides whether a scan re-discovers compares content,
  not last-write time. A rewrite of the same bytes (a checkout, a restore, a formatter) no
  longer re-evaluates MSBuild. `fingerprintFsprojFiles` now pairs each path with a hex SHA-256.
  `observeProjectContent` returns the projects it observed.
- feat!: `scan-metrics.jsonl` records gain `checkStarts`: the FCS checks started while the scan
  ran, across its attempts and any change batch it overlapped. A file count hides a check
  that was cancelled and started again; against `filesChecked` this shows it. Breaking:
  `ScanMetrics.ScanSample` has a new field `CheckStarts`. A record written before it parses
  with 0.

- fix: a repository-host connection that sends no preamble within the bound is logged ("a
  connection sent no preamble within …; it is closed unanswered") instead of dropped silently.
  The read's cancellation cancelled the whole opener, which no handler saw, so an attach whose
  bytes arrived late on a loaded box left no trace in the host log.

## 0.10.0-alpha.63 - 2026-10-01

- fix: a child process fshw spawns no longer inherits the trace recorder's `TESTPRUNE_TRACE_*`
  variables. Run inside a traced test process, a test run or build it started would otherwise
  record into, or pose as part of, that test's trace. A traced launch's own variables, passed
  explicitly, still reach its child.

## 0.10.0-alpha.62 - 2026-10-01

- fix: a repository host no longer idles out under an attach in flight. Its idle check counted
  only registered sessions, and an attach registers its session only after building it (a
  `dotnet --version` probe of up to 30s), so a grace ending mid-attach exited under a client
  about to be told `Attached`. The decision to exit (`RepositoryHost.TryRetire`) now takes the
  attach lock: an attach in flight restarts the grace, and an attach after the decision starts
  nothing and is closed unanswered.

## 0.10.0-alpha.61 - 2026-10-01

- cli: a reused verdict says what its freshness key covered

## 0.10.0-alpha.60 - 2026-09-29

- fix: a check whose answer declared a type incompatible with ITSELF is no longer written
  to the check-result cache. The cache key is the file's content and options, so a
  stored suspect answer was replayed by every later scan of the unchanged file, and only
  a new process cleared it.
- feat: a check that settles holding `fcs-internal` entries re-checks them once for its
  tree before it is graded (`SuspectRecheck`, `Daemon.SettleForVerdict`): each such
  file's cached answer and its project's checker generation are dropped, the tree is
  scanned, and the host settles again. Everything else the daemon holds is kept,
  including the test evidence a completed run earned for the tree, so a check whose
  tests passed grades that run instead of the next check running the suite again. It
  waits for an exclusive run (a test run, a build) to finish rather than interrupting
  it, happens at most once per tree hash, and logs one line naming the files re-checked
  and the survivors.
- feat: `PluginHost.ExclusiveHolders` names the plugins holding an exclusive run,
  counting a finished run whose result fold has not committed.

- change: `MSBUILDDISABLENODEREUSE=1` is injected only into a child whose command line
  invokes `dotnet` — the command itself, or a word of its arguments, so
  `sh -c "dotnet build 2> log"` still gets it. A wrapper that never names `dotnet` is
  left alone; a script that runs `dotnet` itself sets the variable. New
  `ProcessHelper.invokesDotnet`; `mergeDotnetEnv` now takes the arguments
  (`command args env`).
- feat: an accounted teardown (`runProcessAccounted`) can interrupt the overrunning
  tree with SIGINT and give it a grace period before the kill. The interrupt runs on
  the pre-kill snapshot, so descendants re-parented by it are still accounted for, and
  `TreeTeardown.Interrupt` records what was signalled, what refused and whether the
  tree exited in time.
- feat: `ProcessHelper.restoreInterruptDefault` puts SIGINT back to its default
  disposition when the process has it ignored. An ignored SIGINT survives fork and
  exec, so every child would ignore the interrupt too.

## 0.10.0-alpha.59 - 2026-09-29

- fix: a `FileChecked` result stamped with no model generation, or with one other
  than the available model's, is no longer served from or written to the task cache.
  The cache key names the file and its inputs, not the model, so a queued result from
  a replaced model hit the cache and replayed its findings for a file the new model
  had dropped, after the rediscovery had cleared them. Lint and Analyzers refused
  such a result only in their `Update`, which a replay skips. The result now always
  reaches `Update`.

- fix: `RepositoryIdentity.canonicalize` no longer lists each directory on the way to
  learn how a path component is spelled on disk. On macOS it asks the entry itself
  (`getattrlist` for its stored name). On Linux the name as given is already the stored
  name. The listing cost time in proportion to the number of entries in each parent
  directory, and a symlink resolution repeated it for every hop. Under a temporary
  directory of 100,000 entries, one symlink-loop resolution took 2 s, and every daemon
  canonicalizes its root when its watcher starts. Other platforms still list the
  directory.

- fix: a cold scan of a large repository no longer drives the daemon into an
  allocation storm (a heap of tens of GB of garbage, hundreds of threads and most of
  its time in GC). Every file of a scan tier was checked at once, and each check
  rebuilt the snapshot of its project and of every project upstream of it; the
  builds block, so the thread pool grew by starvation and each new thread built more
  snapshots. `CheckPipeline` now runs at most `maxConcurrentChecks` checks at once
  (default: the processor count; waiting holds no thread), and shares project
  snapshots between checks through `ProjectSnapshots.SnapshotMemo`: a project's
  snapshot is built once per distinct inputs (source versions, reference stamps,
  upstream snapshots, frame, generation), which every check still re-reads.
  `ProjectSnapshots.buildFramedWith` takes the memo; `buildFramed` shares nothing,
  as before. `Framed` carries its `SnapshotKey`.
- feat: the watchdog's heartbeat reports the process's thread count, and a heap
  valve backs the fix above up: when the GC heap exceeds a quarter of the memory the
  GC may use and no gen2 collection has run for two minutes, the watchdog forces one
  compacting gen2 collection, logs `HEAP VALVE FIRED`, and reports it in `status`
  (`fshw-heap-valve` in `GetStatus`, `heapValve` in `GetDiagnostics`). It fires at
  most once per two minutes. It firing means the daemon's allocation has regressed.
- The scan logs its check concurrency peak and how many project snapshots it built.

- fix: a macOS daemon opens one FSEvents stream instead of 2 + one per FileCommand
  pattern, and the kernel drops events from its tooling directories before they are
  queued. fseventsd buffers every per-file event for every stream until the process
  reads it. Each `FileSystemWatcher` the daemon opened for top-level solutions and for
  each FileCommand pattern was another stream over the whole worktree, with no
  exclusions and no coalescing: `node_modules/`, `.fshw/`, `.jj/`, and, for a daemon at a
  repository's primary checkout, every build in `.workspaces/`. While a busy daemon read
  slowly, fseventsd held all of them. The watcher is now one stream over the worktree
  root with `.jj`, `.git`, `.fshw`, `node_modules`, `.devenv`, `.direnv`, `.idea` and
  `.workspaces` excluded in the kernel (`Watcher.kernelExclusions`). It routes F# inputs
  under `src/`/`tests/`, top-level solutions and FileCommand patterns as before. The
  excluded names are directories the polling watcher already never walked. Measured
  with a nested checkout's build plus `.fshw`, `node_modules` and `.jj` writes: the
  checkout's daemon had events queued for 2,566 file events across 4 streams, and now
  for 79 on 1. The primary checkout's daemon went from 2,487 to 0. The same two
  relevant edits reached both.
- fix: a repository host gives each worktree session its own FSEvents stream over its
  own root, with that root's tooling directories and nested checkouts excluded in the
  kernel, the same as a standalone daemon. The host had one stream over the primary
  checkout. FSEvents takes at most 8 exclusion paths per stream, so that stream could
  exclude only the primary's tooling directories: every nested session's
  `node_modules/`, `.fshw/` and `.jj/` writes were still queued for the host. Events are
  still routed among the sessions under one anchor, and a checkout nested outside
  `.workspaces/` reaches only its own session (`PoolStats.EventsOwnedElsewhere` counts the
  copies its parent's stream saw). Measured with a primary and a `.workspaces/` session
  attached, and 100 writes each into the nested checkout's `node_modules`, `.fshw`,
  `.jj`, `obj` and `bin` plus one source edit per checkout: 502 events received on 1
  stream before, 202 on 2 after (only `obj`/`bin` under `src/`, which no kernel exclusion
  can name, and the two edits). Both edits were delivered. `Watcher.kernelExclusions`
  takes only the root.
- A FileCommand pattern no longer matches files under the directories above (for
  example a `CHANGELOG.md` inside a nested `.workspaces/` checkout), matching what the
  polling watcher already did.
- `MacFsEvents.createWithCoalesced` is removed. Use `MacFsEvents.createExcluding`.
- `DaemonOptions.Restore`: what restores a project whose `obj/project.assets.json` is
  missing or stale before it is checked, given the repository root. Defaults to
  `DepsFreshness.productionRestoreRunner`; a test daemon can inject a fake so it never
  runs `dotnet restore`.
- fix: a repository host no longer runs forever holding a session no client knows of.
  The host answered an attach under the 10-second bound meant for reading the
  client's preamble, so on a loaded machine an attach that took longer registered its
  session and then had its answer cancelled: the client reported "the repository host
  sent no reply", and the session, which nothing would ever stop, kept the host from
  going idle. The bound now covers reading the preamble only, and an attach whose
  answer cannot be delivered ends the session it started
  (`RepositoryIpc.EndpointHandlers.Undelivered`).
- fix: a daemon, or a repository host's session, now shuts down once its worktree root
  is deleted, instead of watching a directory that no longer exists until it is
  killed. A host whose sessions have all ended this way then exits after its idle
  grace. The daemon writes a token to `.fshw/root-witness` when it starts and checks
  for it every 30 seconds (`DaemonOptions.VanishedRootCheckEvery`); checking that the
  directory exists is not enough, because the daemon's own next write creates it again.
- feat: `FsHotWatch.Json` holds the field accessors over a parsed `JsonElement`
  (`tryProp`, `tryString`, `tryInt`, `tryInt64`), which answer "absent" for a
  non-object element or a field of the wrong kind instead of throwing; the CLI's
  readers share them. `ProcessHelper.tryPositiveSeconds` is the one reading of an
  `FSHW_*_SEC` deadline override (the verdict, launch and wedge deadlines).
  `PluginCtxHelpers.beginRun` reports `Running` and returns the run's clock, and
  `PluginCtxHelpers.timedOutWith` reports a timed-out run in the order the recorded
  `TimedOut` outcome requires; Lint, Analyzers, FormatCheck and FileCommand use them.

## 0.10.0-alpha.58 - 2026-09-28

- fix: a scan no longer re-discovers forever, failing every `check` with "SCAN MODEL
  KEPT CHANGING", when the workspace loads a project from outside the discovery roots
  (a project reference outside `src/` and `tests/`) that has an
  `obj/project.assets.json`. The check added in 0.10.0-alpha.56 compares each
  registered project's assets file with the bytes read before its model was loaded,
  but only projects under the discovery roots were ever read, so such a project's
  assets file counted as changed on every attempt. A re-discovery now also records the
  assets bytes of every project the model it replaces held, so the same bytes trigger
  at most one re-discovery.

## 0.10.0-alpha.57 - 2026-09-28

- fix: a repository's `.gitignore` / `.fantomasignore` no longer ignore files outside
  the repository. `PathFilter.loadIgnoreFile` matched such a file by its `../`-relative
  path, so a pattern like `tmp/` matched every file under Linux's `/tmp`, and the format
  check reported "no files to check" for them. Out-of-repo paths are now never ignored,
  as `PathFilter.isExcludedPath` already treated them.

## 0.10.0-alpha.56 - 2026-09-28

- fix: a cold `check` no longer reports "The namespace or module 'Xunit' is not defined"
  (or the same error for any package type) for code that compiles. A scan loads its
  project model, then waits for the build before type-checking. On a tree that was
  never restored, that build is the first restore. The model was loaded without
  `obj/project.assets.json`, so its options held no package references, and the
  project-file fingerprint could not see the restore because no `.fsproj` changed.
  Before a scan checks a project, it now compares the project's assets file with the
  bytes the model was loaded from, after the build and the deps gate (either can
  restore). When they differ, the scan re-discovers and re-captures the model before
  checking. The comparison ignores the `project.restore` block, so a restore that
  changed only how it was invoked re-evaluates nothing. New:
  `ContentDedup.Tracker.ChangedSinceObserved`.

## 0.10.0-alpha.55 - 2026-09-27

- fix: a project change is no longer re-evaluated after a re-discovery has already
  applied it. There were two ways it happened. A scan compared the project files against
  the stamps of its OWN last discovery, so the next scan after a change batch had
  re-discovered a checkout (for example the next `confirm`'s) re-discovered the same
  bytes and replaced the model mid-run. And a change batch keeps its "changed" answer
  across its retries and, when it fails, across the next request. So a batch superseded
  by that re-discovery re-evaluated the same `.fsproj` files again. Scans now compare
  against the stamps the last successful re-discovery on any path read. A batch counts
  a project input (`.fsproj`, `.props`, `.sln`, `project.assets.json`) as changed only
  while no re-discovery has loaded its current bytes
  (`ContentDedup.Tracker.ObservedAsCurrent`).
- fix: a watcher change whose admission outlives the 5 s wait now logs "change admission
  still pending … it stays queued and is applied when the daemon's store frees" instead
  of "change not admitted". The change was never dropped; only the wait gave up.

## 0.10.0-alpha.54 - 2026-09-27

- feat: every published project model carries each project's compile-input identity
  (`ProjectModel.ProjectInputs`: its options hash folded with its reference closure),
  read through `HostSnapshot.ProjectModelInputs` and the new
  `ProjectGraphAccessor.ObserveProjectInputs`. Test evidence earned under an earlier
  model is read as evidence about the current one when every project it vouches for is
  unchanged. Breaking: `ProjectGraphAccessor` has a new field, and the store has a new
  `PublishProjectModelWithInputs`.
- feat: logging. A scan re-discovery names each project file whose stamp moved. A scoped
  re-evaluation says which re-evaluated projects' compile inputs actually changed and
  which it left unchanged, which tells a real input change from a restore that rewrote
  a file with the same meaning. A written solution file is named too.
- feat: internal `EarnedEvidence.retainedForRun`, the evidence a named run earned while
  it belongs to the current model.

## 0.10.0-alpha.53 - 2026-09-26

- feat: `ProcessHelper.spawnCounts` (children forked directly and started through a
  spawn helper, cumulative), a `spawn via=… cmd=… pid=…` log line per spawn, and the
  same counts in scan metrics. Breaking: `ScanMetrics.ScanSample` has new fields
  `DirectSpawns` and `HelperSpawns`. A record written before them parses with 0.
- feat: `SpawnHelper`, a small long-lived process that starts children on the daemon's
  behalf so the daemon need not fork. When a helper is installed,
  `ProcessHelper.runProcessObserved` (hook steps) starts through it; once the helper is lost,
  spawns start directly again. The CLI installs one when `FSHW_SPAWN_HELPER=1`. New
  public type `SpawnHelperException`. `ProcessRegistry` now owns children
  through an internal `IOwnedChild`, and its public members are unchanged.

- fix: the workspace-local task cache now reads back findings keyed by a plugin
  identity rather than a file (`<build>`, a file command's `<name>`). It wrote them as
  `external:<build>` and then refused that spelling on read, so the build and every file
  command missed on every lookup: each warm `check` ran a real `dotnet build` even when
  nothing had changed. Such keys are now stored verbatim as `ledger:<key>`. Entries
  written before this read as a miss once and are rewritten.

## 0.10.0-alpha.52 - 2026-09-26

- fix: a project with more files than the checker keeps no longer reports its own types
  as incompatible with themselves (`'X' … but here has type 'X'`). FCS keys a file's
  type-check by the content of the file and of those before it, not by the upstream
  type-checks it was computed from, and it releases entries least-recently-used first —
  which, since a check reaches a project's files in dependency order, means the top of the
  project goes first. Once a collection freed a released upstream file, the next check
  computed it again, declaring its types a second time, and folded in the downstream
  files it still held, which name the first declaration. No cancellation or invalidation
  is involved; the working set only has to exceed `20 × checker.cacheSizeFactor` files
  (2,000 at the default). The daemon's checker now keeps every current per-file
  type-check whatever the factor (new `Daemon.checkerCacheSizes`); FCS still keeps one
  version per file and project, so this holds what a full check computes anyway, and the
  factor still bounds every other cache.
- feat: `EarnedEvidence.wholeProjectGap` names the runnable projects the current model's
  evidence does not cover with a whole-project run, so a launch can run them in full and
  earn evidence that supports a green.

## 0.10.0-alpha.51 - 2026-09-26

- fix: a project-file change that re-discovers the model on the scoped path no longer
  leaves the projects it did not re-check without results for the new model. The seal
  (`BatchChecked.Retained`, new `RetainedResults`) names the files whose standing results
  carry over from the replaced model. A project outside the changed set is carried only
  when its compiler options are identical across the re-discovery. One whose options
  moved is now re-checked, where before it kept results from the old options. Breaking:
  `BatchChecked` has a new field.
- fix: a `FileChecked` served from the task cache still reaches a plugin state that
  records per-file outcomes. The framework hands it the replayed result, the published
  model and the cached run's outcome, so a replay records the same result a run would.

## 0.10.0-alpha.50 - 2026-09-26

- fix: a change batch that re-discovers the project model now seals the new model even
  when it has no checkable files, as the cold scan already does for an empty cohort. An
  analysis-only daemon (no test projects) used to earn no receipt for that model, so
  `check` reported "no evidence receipt … at project model generation N" and exited 2
  until something re-scanned. On macOS a watcher echo of a project file under a
  symlinked root (`/var` → `/private/var`) could trigger that re-discovery on its own.

## 0.10.0-alpha.49 - 2026-09-26

- fix: a timed call (`runWithCancellableTimeout`, `runWithCancellableTimeoutTracked`,
  `runWithTimeout`) no longer starts a new thread. Its work runs on a reused
  `fshw-deadline-worker` thread; one is added only when none is idle, so work abandoned
  at its deadline still never holds up the next call. Lint and the analyzers used to
  create and retire one thread per file checked. Timeout, cancellation and outcome
  reporting are unchanged.

## 0.10.0-alpha.48 - 2026-09-26

- fix: a restore by a second tool no longer reads as a project change. The content
  tracker compares `obj/project.assets.json` with its `project.restore` block removed
  (raw bytes when it does not parse), so a rewrite that changes only restore metadata —
  a JavaScript compiler's project cracker records its own `restoreLockProperties` — no
  longer re-runs MSBuild evaluation and re-checks the project and its dependents. The
  change batch logs the project inputs whose content changed by their own paths.

- fix: a scan request admitted before a running scan began reading the tree is answered
  by that scan instead of running a second full scan. `check` against a daemon still in
  its cold scan used to queue one extra full scan per waiting client. A request admitted
  later is still a real scan; a scan that left files unchecked, or whose project files
  changed after its model was captured, answers nothing.

- fix: a check of a file joins a running check with the same project, checker generation
  and snapshot key instead of cancelling it and asking FCS again; a running check of a
  different snapshot is still superseded by a newer call, and an older call gives way.
  Cancel and join lines name both callers (`scan`, `change batch`) and whether the
  snapshot key changed; `Checking N files after change` is logged at info with the
  changed files that caused it.

- feat: the heartbeat adds the 1-minute load average, the GC heap size and the
  gen0/gen1/gen2 collections since the previous heartbeat. `OperationWatchdog.Watchdog`
  takes an optional `resources` reader; `ResourceReading`, `readResources`,
  `loadAverage` and `resourceSuffix` are new.

## 0.10.0-alpha.47 - 2026-09-25

- feat: `PluginWork.resultFirst work` lets a run's result fold ahead of the dispatched
  events queued before it. Once the result is in the mailbox, the plugin's own messages
  (`Custom`) fold in their own order until the result has, then dispatched events resume
  in theirs. So the result folds once the fold in flight commits, not after the whole
  backlog. Undeclared runs keep the first-in, first-out mailbox. docs/writing-plugins.md,
  "Result ordering", gives the contract and when a plugin may declare it.
  `PluginWork.isResultFirst` reads the declaration.

- **BREAKING:** `PluginCtx.IsRunning: string -> bool` is replaced by
  `PluginCtx.SlotHolder: string -> SlotHolder` (`Free | LiveRun | Fold`). `IsRunning`
  read false while a finished run's result fold still held the key, yet a claim on that
  key returned `SlotBusy`; `SlotHolder.Fold` names that case. `ctx.IsRunning key` is
  `ctx.SlotHolder key = SlotHolder.LiveRun`. `CommandCtx` and `CommandReadCtx` keep
  `IsRunning`.

- feat: the watchdog heartbeat carries the GC pause share since the previous heartbeat
  (`GC.GetTotalPauseDuration` deltas), e.g. `heartbeat: idle; gc-pause 1.00% (300ms of
  30s)`, so a daemon log shows what a runtime GC setting costs. `OperationWatchdog.Watchdog`
  takes an optional `gcPauseTotal` source; `gcPauseSuffix` renders it.

- fix: the daemon hands Ionide.ProjInfo's `Init.init` the `dotnet` muxer at its real
  location, so the `DOTNET_HOST_PATH` it writes into the daemon's own environment names the
  directory that holds `sdk/`. Through a symlinked PATH entry (a Nix wrapper, mise, Homebrew)
  it named the symlink's `bin/`, and in-process FCS, which finds the SDK beside
  `DOTNET_HOST_PATH`, resolved a script with no framework references and aborted its check.
  `ProcessHelper.installedDotnet` is the resolution, shared with the spawn path.

- fix: `DOTNET_INTERNAL_ThreadSuspendInjection` is in `SessionScope.processOwned`, so a
  repository host the CLI launched with thread-suspend injection off still accepts a shell
  that does not set it, instead of refusing the attach as an MSBuild environment mismatch.

- perf: `CheckPipeline` observes a canceled check through `IsCancellationRequested`
  instead of throwing `OperationCanceledException`, so a superseded check no longer
  unwinds an exception (which, on macOS, walks the unwinder under dyld's loader lock and
  prolongs GC thread suspension). Results, logging and caching are unchanged: a check
  canceled before FCS logs `Cancelled: <file>` at debug level, one canceled after FCS
  logs the same `Failed to check <path>: The operation was canceled.` error as before,
  and neither returns nor caches a result.

- fix: a check whose answer declared a type incompatible with ITSELF is re-checked
  whenever the project's checker state has been dropped since the check began, without
  spending the drop budget. The budget allowed one drop per project per five minutes,
  so under load the first faulty file to finish spent it and every other check of that
  project already in flight kept its answer from the dropped state. The budget now
  bounds only how often state is dropped, and the spend, the drop and the generation
  read are one atomic decision per project.
- fix: two more FS0001 shapes are recognised as a type incompatible with itself:
  `The type 'T' does not match the type 'T'`, and the pattern-match and `if` branch
  messages (`… which here is 'T'. This branch returns a value of type 'T'.`). These
  templates drop the constraint text, so a render naming a type variable is refused.
- fix: every other error of a check that reported a type incompatible with itself is
  reported under `fcs-internal` at its own severity instead of under `fcs`. Such a
  check has shown its answer for the file is not a reading of the code, and its
  knock-on errors (an inferred type that no longer unifies, a match that no longer
  looks complete) cannot be recognised by message. They are never demoted to `Info`,
  which could let a genuinely broken file go green.
- feat: `PluginActivity.AnalyzersPluginName`, the analyzers plugin's ledger key.
- fix: the `fcs-internal` ledger text no longer claims every surfaced fault survived a
  re-check.
- obs: `check start` and `checked` lines name the project's checker generation and a
  snapshot key; a denied re-check logs who spent the budget and when; a cancellation
  of an in-flight check logs how many other in-flight checks share its project
  type-check.

## 0.10.0-alpha.46 - 2026-09-25

- feat: `HookStep` — a running hook step (label, index and count, command, pid, bound),
  its one rendering (`HookStep.describe`), and a `Tracker` that holds it for as long as it
  runs; `HookStep.asSubtasks` holds it as a plugin subtask, so the wait and wedge lines
  name it.
- feat: `ProcessHelper.runProcessObserved` — `runProcess`, telling a callback the child's
  pid as soon as it is running.

- feat: `CommandPreprocessor` — an `IFsHotWatchPreprocessor` over a configured command,
  for a generator that rewrites files in place before the build and the checks see
  them. Its writes are attributed by content (each declared path hashed before and
  after), so its own echo never re-triggers it, and are reported in the watcher's path
  form. A non-zero exit, a timeout or a command that cannot start is a refusal.
- feat: preprocessors run in registration order, and each is offered the files the
  ones before it rewrote. The files a preprocessor rewrites join the batch the plugins
  receive, whether or not the batch held them. `PluginHost.PreprocessorNames` lists
  them in run order.

- fix: a gate no longer fails because a read of in-memory state timed out. Plugin
  statuses and the error ledger were each owned by an agent that answered reads from
  its mailbox, so with the thread pool saturated — a daemon busy running the very
  tests the check asked for — a read waited 30s for the agent to be scheduled and
  raised. One such read failed `WaitForComplete`, `GetStatus` or the whole scan, and
  the CLI reported "Could not connect to daemon" for a daemon that was alive and
  working. Both are now written under a lock on the writer's own thread and publish an
  immutable snapshot; `PluginHost.GetStatus`/`GetAllStatuses` and every `ErrorLedger`
  read answer from the last snapshot without waiting on any other thread. A write is
  visible to the next read on any thread as soon as it returns, so a plugin that
  reports findings and then goes terminal is never read as terminal and clean.
- fix: an `ErrorLedger` write that throws now stops the ledger at once: every later
  read raises, instead of timing out after 30s. `AgentCrashed` still reports it.
- fix: `ErrorLedger` reporters (the `.fshw/errors` file mirror) no longer run under
  the ledger's lock. Each write queues its notifications in write order and one
  dedicated thread delivers them, so a plugin thread never waits on another plugin's
  disk I/O, and a reporter that writes back into the ledger no longer loses those
  findings. A reporter that fails is still recorded as a `failed to record` error
  entry, and a reporter or log sink that throws (a full disk) no longer stops the
  ledger.
- fix: `fshw` diagnostics read plugin statuses before the error ledger, so a plugin
  that reported findings and finished between the two reads is no longer returned as
  "Completed, 0 errors".

- fix: a caller waiting for a supervised or debounced queue's admission or close,
  or for the daemon's scan admission, gives up within its bound however busy the
  thread pool is. The bound was kept by a timer whose callback needs a pool thread,
  so with the pool saturated a 5s wait ran for as long as the pool stayed busy.

- fix: `Daemon.Run`, `Daemon.RunWith` and a child process scope started on the
  caller's thread (`Async.StartImmediate`) no longer leave their process registry in
  the caller's context once they first wait. The caller's spawns stay the caller's,
  and are not refused after the daemon or scope has shut down.

- Fix: the check cache no longer serves a result typed against a referenced project's
  old build output. The compiler types a file against a referenced F# project's output
  whenever that output is at a real path and at least as new as the project's
  sources. A rebuild that changed the output and not the sources (sources restored
  with their old timestamps, then rebuilt) served the old diagnostics. Each entry now
  records the bytes of every real-path project output its check referenced, and is
  served only while each output still holds them. A mismatch re-checks. Outputs under
  a virtual root are typed from their sources, so they are not recorded, and framed
  worktrees whose builds differ in bytes still share entries.

- Fix: a project reference at a real path is stamped by its output assembly's bytes
  again, in per-worktree daemons and for unframed host projects. A reference to a
  framed project, under the virtual root, keeps its upstream's closure as its stamp:
  nothing exists at that path, so the compiler types the upstream from its sources.
  Since the virtual-root change, a real-path reference had been stamped by its
  upstream's sources. The compiler types against a real-path output whenever it is
  at least as new as those sources, so a rebuild that changed the output and not the
  sources left results typed against the old output.

## 0.10.0-alpha.45 - 2026-09-24

- fix: a repository host's session serves its RPCs in the session's context: its
  process scope, log sink and client environment, as a daemon on its own pipe does.
  The host's endpoint served them in the host's own context, so what a plugin command
  spawned while handling a call was not reaped with its session, and what the call
  logged went to the host's log. `DaemonRpcConfig` gains `Context`.

- fix: a daemon's process registry is the daemon's. Building a daemon in-process no
  longer leaves its registry installed in the caller's context, so a spawn the caller
  makes afterwards is the caller's, and is not refused once the daemon is disposed. A
  plugin's work, inline or exclusive, runs in the context it was registered in, whoever
  dispatches to it, and `Daemon.RegisterHandler` registers in the daemon's scope, so
  what a plugin spawns is still reaped when its daemon stops.

- fix: `Daemon.RunWith` and `RepositoryHost.run` start their IPC server on their own
  thread, so a daemon or host accepts connections before its startup goes on. Queued to
  the thread pool, a loaded box could leave a client probing for it with nothing
  listening.

- A per-file plugin's replayed summary ("N files examined, M replayed from cache") now
  counts the current run, not everything since the daemon started. A run is the set of
  files one scan or change batch checked. A rescan that serves both of a repository's
  files from cache used to read "3 files examined, 3 replayed" because of earlier runs,
  and now reads "0 files examined, 2 replayed". Two sessions of one repository therefore
  report the same run the same way, whichever of them filled the shared cache first.
  The `task-cache` debug line for a hit or miss now names the file.

- Each per-file FCS check now logs `check start <file>` when it begins, and
  `checked <file> in Nms (snapshot Xms, fcs Yms)` when it succeeds. The split shows
  whether a slow check is spent building the project snapshot or in the checker itself.
  A change batch that waits 100 ms or longer for a settled project model says so at
  debug level.

- feat: a repository host checks every worktree under one virtual root, so a project
  whose content is the same in several worktrees is checked once and its results serve
  them all. `ProjectSnapshots.buildFramed` checks each project under the frame its
  session chooses (`PathFrame`, `SessionFrames`); `CanonicalProjects` keeps one content
  per project shared, and a session whose project differs checks it at its own paths.
  A project that reads its own location (`__SOURCE_DIRECTORY__`, `__SOURCE_FILE__`,
  `#line`, a type provider, `--version:@`, `--load`, `--use`, a response file) is never
  shared (`FrameExclusions`), and the host's log says which and why. Diagnostics, and
  analyzer and TestPrune results, are rebased to the worktree's paths.
  `FileCheckResult.Frame` names the frame a result was checked under. A host refuses to
  start while its virtual root exists (`HostRun.VirtualRootExists`).

- feat!: a repository host's sessions of one checker configuration check through one
  checker (`CheckerPartitions`), so they hold one copy of the framework imports and
  `TcGlobals`. `DaemonHosting.hostedBy` takes the partition's checker factory, and
  `HostingSeams` gains `Checker`: a hosted session's full rediscovery drops only its
  own projects, never its siblings'. `Daemon.Checker` exposes the checker a daemon
  checks through.

- feat: a repository host can serve many worktrees from one process, each as its own
  session of today's `Daemon`.
  - `SessionRegistry` builds each session in its own scope: a log sink, the client's
    environment, and its own process registry. A session that ends for any reason is
    removed alone.
  - `RepositoryHost` attaches a worktree as a transaction and refuses loudly. It
    covers the attach handshake (now protocol 2, which carries the client's
    environment), MSBuild-relevant environment, SDK, and the worktree's own lock.
  - `RepositoryIpc` serves one endpoint per repository, with a preamble naming each
    connection's session and invocation.
  - `SharedWatchPool` and `WatchRouter` share one FSEvents stream per repository
    anchor and route each event to exactly one session.
- feat: `Daemon.RunWith` serves through whatever it is handed; `RunWithIpc` is that
  over its own pipe. `DaemonOptions.Hosting` marks a hosted session: it watches
  through the host's stream, never clears process-wide compiler caches, and records
  resources as the host's (`scope` in `scan-metrics.jsonl`).
- feat: every checked change cohort logs `[check] settled epoch=E after=Nms files=K`.
- fix: the analyzers' withheld-typed-tree latch belongs to the plugin instance, not
  the process.
- feat: `ProcessHelper` spawns from the session's environment when one is in scope,
  and looks a bare command up on that environment's `PATH`.
- fix: a host with no plugins registered settles once it owns no work. A
  configuration that turns every plugin off (`{"build": false, "format": false,
  "lint": false}` and nothing else) used to leave `check` waiting out the whole
  verdict deadline, and `--run-once` its 30-minute settle. The `WaitForComplete` log
  line now names the bound it applied, and a plugin-free host that times out names
  the work it still owns.
- fix!: invalidating a project no longer makes the checks already under way report its
  types as incompatible with themselves (`The type 'X' is not compatible with the
  type 'X'`). `ProjectSnapshots.invalidate` removed the project's entries from the
  checker's caches while other checks of the project were still running. Such a check
  then type-checked a removed file again, or took another check's new result for it,
  against results it already held, so one file's types existed twice. A scan that
  re-checked one self-incompatible diagnostic that way produced more of them in the
  project's other files. `invalidate` now moves the project to a new generation
  instead: the snapshots `ProjectSnapshots.build` makes afterwards stamp its
  references differently, so the project and everything downstream of it are
  type-checked again under new cache keys, and nothing a running check depends on is
  removed. Breaking: `ProjectSnapshots.build` takes a new first argument, the
  generation of each project (`ProjectSnapshots.generationOf checker`), and
  `ProjectSnapshots.Generation` is new. The self-incompatible re-check builds its
  snapshot again after invalidating. Under a repository host's virtual root a project's
  generation belongs to the virtual identity its sessions share: the self-incompatible
  re-check moves every session sharing it to a new generation together
  (`ProjectSnapshots.invalidateShared`, with the aliases `recordFrame` records), while a
  session's own rediscovery or project change (`invalidate`) leaves it where it is,
  since the shared key already carries the project's content.
- fix: a full rediscovery no longer makes the checks already under way report types
  as incompatible with themselves. A standalone daemon called `InvalidateAll` and
  `ClearLanguageServiceRootCachesAndCollectAndFinalizeAllTransients`, which both
  replace the TransparentCompiler's caches under the running checks: the same race
  as removing one project's entries. `Daemon.dropForRediscovery checker projects`
  now moves every project it is handed to a new generation, in both hosting modes,
  and removes nothing. FCS keeps one version of each cache entry strongly (per
  project, and per file of a project), so each entry the new generation computes
  demotes the previous generation's version to a weak reference, and the next
  collection releases it. No full collection is forced on rediscovery.
  `HostingSeams.ClearsProcessCaches` is gone (nothing clears them), and a source guard
  refuses `InvalidateAll`, `ClearCaches`, `InvalidateConfiguration` and
  `ClearLanguageServiceRootCaches*` anywhere in `src/`.
- fix: a project is type-checked with one source list, whether one of its own files
  is being checked or a project downstream of it is. `CheckPipeline.RegisterProject`
  stored each project's options with the files generated under obj/ and bin/ removed,
  while downstream projects reached it through their unfiltered `ReferencedProjects`.
  The checker keys its per-project and per-file caches by project, so the two source
  lists were two versions of every entry. Checking a downstream project demoted the
  project's own warm type-checks, and the project's own check was then type-checked
  again. (Both lists share one set of imports, which FCS keys without the source
  files, so this was CPU, not retained memory.) The
  project's own check also missed code generated into obj/ that its files use, and
  reported it as not defined. `RegisterProject` now keeps the options whole and only
  leaves the generated files unregistered, so they are still never checked on their
  own. The check-result cache's options hash changes with the source list, so each
  project's cached check results are recomputed once after upgrading.
- fix!: a checkout's jj/git layout is read in one place,
  `RepositoryIdentity.resolveWorktree`, which now also returns the checkout's `Kind`.
  The shared cache namespace (`RepoIdentity.namespaceOf`) derives from the same
  canonical common store as the `RepositoryId`, so it no longer disagrees with it:
  two repositories under a directory named `worktrees` no longer share a namespace
  (git's common directory is read from `commondir`, not cut at `/worktrees/`), and a
  git worktree of a colocated jj repository shares its jj workspaces' namespace. A
  layout that cannot be read still falls back to a private namespace.
  `RepoIdentitySource` is now `Store | Unreadable`; `CheckoutKind` moved to
  `RepositoryIdentity` (`CheckoutKind.isSecondary`, `CheckoutKind.describe`);
  `RepoIdentity.checkoutKind` and `canonicalGitDir` are gone.
  **A workspace may miss the shared cache once after upgrading**: namespaces are now
  built from canonical paths (symlinks resolved, e.g. `/private/var` rather than
  `/var` on macOS, and each name spelled as stored on disk) and git's `commondir`,
  and a checkout under no VCS is keyed as a standalone store. Wherever that moves a
  repository's store path, its namespace directory changes and starts cold.
- refactor!: removed `CheckPipeline.FingerprintTime`, `CheckPipeline.FingerprintTablesBuilt`,
  `UpstreamFingerprints.ComputeTime` and `UpstreamFingerprints.TablesBuilt`. Nothing read
  them; the fingerprint memo no longer times or counts its own work.

## 0.10.0-alpha.44 - 2026-09-23

- fix: a per-file result a plugin finishes while an exclusive run owns its status is
  still written to the task cache. The funnel withholds the status publication, as
  before, but a per-file entry carries no summary and replays through the same funnel,
  so the next scan replays the file instead of re-running its work. A cold scan analyses
  its files while the run it started is in flight, so a `check` after a cold `check` or
  `confirm` re-analysed every file. A whole-run entry still captures only a terminal
  that landed.

- fix: a rewrite that leaves a file's bytes unchanged no longer re-typechecks the
  projects downstream of it. The check pipeline builds the checker's project
  snapshots itself (`ProjectSnapshots`) instead of handing it project options, so
  every source file is versioned by its content hash, not its last-write time, and
  every `-r:` reference inside the repository by a stamp derived from its content
  hash. A no-op rebuild of an upstream assembly, a restore or a checkout used to
  discard the type-check work of every project downstream of the file it rewrote. Two
  checkouts with identical content now produce identical file versions and reference
  stamps. The hashes come from the memo the check-result cache's upstream
  fingerprints already keep, so a file is read again only when its stat moves.

- fix: invalidating a project now clears what the checker holds for it. The options
  overload of `InvalidateConfiguration` clears nothing on the TransparentCompiler the
  daemon uses, so both the per-project invalidation on a project change and the
  one-time re-check of a self-incompatible type diagnostic went to FCS's cache
  unchanged. Both now invalidate by the project's snapshot identity.

- feat: `DaemonOptions.CheckerCacheSizeFactor` (default `Daemon.DefaultCheckerCacheSizeFactor`,
  100) sets the checker's `TransparentCompiler.CacheSizes`. The checker is built by
  `Daemon.createCheckerWithCacheSizes`, and `createChecker ()` stays at the default.

- feat: exclusive work carries consumer leases, so a run nobody is waiting for any
  more stops holding the box. A plugin command runs under its requester's token (the
  IPC server's per-connection token), and every intent it enqueues is held by that
  client; the daemon's own wants (the watcher, a plugin's own event, a result fold)
  hold a lease no client can release. Coalescing merges the consumers, and the
  daemon's lease absorbs any client's. When the LAST lease is released: a queued
  intent is withdrawn (its receipt fails; it never folds), and a running run is
  cancelled only if its work was declared `PluginWork.cooperativeSafe`. Its process
  scope is reaped, no result folds and no failure is recorded (a result it returns
  after its processes were killed is dropped too), a shared resource goes back in the
  state the run was handed, and the status its `Running` displaced is reported
  again. Undeclared work still runs to completion. One client leaving never cancels
  work another client or the daemon still needs.

- fix: a client that disconnects mid-call no longer leaves its RPC running for
  nobody. The IPC server builds one RPC target per connection and cancels it when the
  connection drops: the call is released and retired from the operation watchdog at
  once (it no longer shows as in flight), and a `RunCommand` handler's own async runs
  under that token, so work it does inline stops at its next cancellation point. Work
  the call only WAITS on is shared and keeps running: plugin runs (including a run a
  command queued on a plugin's key, e.g. `run-tests`), the daemon-wide terminal and
  scan waits, triggered builds and re-runs, and formatting on the change agent. One
  waiter leaving never cancels what another client or the watcher still depends on.

- fix: a finished run keeps its `Running` status until its result fold commits. The
  status funnel dropped an unrelated terminal only while a worker was live. Once the
  worker finished, its result fold could sit in the mailbox behind a long fold, and a
  per-file `Completed` reported in that window replaced the run's `Running` while the
  plugin still owned the run. The verdict wait then saw owned work with nothing Running
  and declared a false WEDGED the moment a declared bounded fold ended. The funnel now
  drops such a terminal until the run's verdict is folded (`Snapshot.OwesRunVerdict`);
  the result fold's own report still lands.
- feat: `RepositoryIdentity` — distinct, stable identities for a repository host that
  serves many worktrees. `RepositoryId` digests the canonical COMMON metadata store and
  its provider, so every jj workspace (primary or secondary) and every git worktree of
  one repository share it, a `git worktree add` made from a colocated jj repository
  joins that repository (proven by jj's `git_target` pointing back), and two
  independent clones never collide, even with the same origin URL. `WorktreeId` is one
  canonical physical root within the repository: a worktree deleted and recreated at
  the same path keeps it. `SessionIncarnation` is a host-minted nonce, so a recreated
  worktree cannot accept its previous life's completions. Roots are canonicalized
  component by component — every symlink resolved, `..` applied physically, each name
  spelled as stored on disk — so symlinked and case-variant spellings are one worktree.
  Git's common directory is read from the `commondir` file git writes rather than
  guessed from a `/worktrees/` path segment. Unlike the cache namespace
  (`RepoIdentity`), an unreadable, malformed or dangling VCS pointer is an
  `IdentityError`, never a guess. `repositoryControlPaths` puts a repository's lock,
  pid, identity, host log and endpoint name under `FsHwPaths.stateHome ()`
  (`$FSHW_STATE_HOME`, else `$XDG_STATE_HOME/fshw`, else `~/.local/state/fshw`) keyed
  by `RepositoryId` — never inside a worktree, so it survives the deletion of any one.

- feat: `AttachHandshake` — the versioned attach handshake (`fshw.attach`, protocol 1)
  carrying repository id, worktree id and canonical root, session-incarnation
  expectation, configuration digest and binary/protocol identity. The host re-derives
  the worktree's identity from the claimed root and checks every claim; `decide` is
  pure. Mixed incompatible clients FAIL LOUDLY: a protocol or binary mismatch, a wrong
  repository, a claim the host's derivation contradicts, an unknown session or a stale
  incarnation is a typed refusal with an explanation — never a restart, which with one
  host serving many worktrees would tear down every sibling session. A request of
  another protocol version, or a malformed one, is still answered with a refusal. No
  host serves this yet.

- `runProcessAccounted` (internal): `runProcess` plus a `TreeTeardown` for a child that
  overran — its tree read from `ps` before the kill (afterwards a survivor has been
  re-parented and cannot be found from the root), the kill's outcome and duration, and the
  members still alive after it, polled with `kill(pid, 0)` for up to ~2s and stopping as soon
  as the tree is gone (not `ps -p`, whose exit code is 1 for some live pids on macOS).
  Survivors are booked with `ProcessRegistry` as leaks. An unreadable table or an unanswered
  probe is reported as unknown, never as none.
  `runProcessTo` / `runProcess` are unchanged.

- Changed: a per-file cache replay's summary carries a tally. It was the plugin's
  ledger counts plus `(cached)`, which read the same whether every file had been
  examined or every file had been served from cache. It now reads
  `M findings (…); E files examined, R replayed from cache (cached)`, counted per
  registered plugin: `E` is per-file results produced by running the handler, `R`
  is per-file results replayed.

- fix: the check-result cache served stale diagnostics, and could not help the scan it
  sits in front of.
  - **Unsound key.** Entries were keyed on a file's own bytes and its project's
    options, not on the sources it is type-checked against. Change a signature in
    project A and a cached file in C (C → B → A) kept its old, clean result on every
    rescan and change batch — including the from-disk rescan `check`/`confirm` force.
    The key now carries `CheckCache.upstreamFingerprints`: the files before it in
    compile order, every source file of every TRANSITIVELY referenced project, and
    in-repo non-project `-r:` assemblies. Unchanged files are re-read only when their
    (mtime, length) stamp moves (`FileContentHasher`).
  - **Fingerprint cost.** Computed once per project per generation
    (`CheckPipeline.BeginGeneration`, called by each scan and change batch) instead of
    per file: 213 (file, project) pairs cost 4 ms as per-project tables vs 126–305 ms
    per lookup; a warm scan of this repository spends 9–21 ms on it. A result is
    stored only if the key re-derived from disk after the check still matches, so a
    check that ran against an upstream edited mid-generation is never written.
  - **Sized below the working set.** A 500-entry LRU against a sequential scan of a
    larger tree evicts each entry just before it is needed: measured **0 of 208**
    hits at the same 27% ratio. `InMemoryCheckCache` now takes a
    `CacheCapacity` — `Entries n` (a fixed budget) or `WorkingSet` (grows to what it
    admits: **208 of 208** hits, warm-rescan CPU 6.7–15.7 s → 0.3–0.5 s, ~250 KB held
    per entry) — and a project filter; the pipeline skips non-admitted projects
    entirely (`IScopedCheckCache`). A fixed bound below the working set is warned
    about once the generation starts, naming the final count.
  - **Unbounded by edits.** A new result for a (file, project) replaces the old one.
- feat: `RepoIdentity.checkoutKind` reads whether a directory is the jj default
  workspace (`.jj/repo` is a directory), a secondary jj workspace (a file), a git main
  checkout, a git worktree, or neither.
- The daemon logs the cache's state at startup (`describeCheckCache`), including
  `OFF`, so an inert cache no longer reads as a working one.
- fix: every agent round-trip in the daemon is bounded. `PostAndReply` with no
  timeout waits FOREVER, and all nine call sites in `src/` — seven in the error
  ledger, two in the plugin host's status agent — passed no timeout. A mailbox that
  stops draining then hangs every caller permanently rather than the agent, and these
  readers are on the gate's path. On expiry the call RAISES, which is the behaviour
  this wants: an agent that cannot answer must not be read as an agent with nothing
  to say, because returning an empty result would turn a wedged ledger into a green
  verdict.

- feat(analyzers): `FSHW-WAIT-002` fails the build on a `PostAndReply` family call
  with no timeout, in production sources, with a `FSHW-WAIT-002 ok: <reason>` opt-out
  so the exceptions stay countable. Matched in both AST spellings: a compound
  receiver folds to `DotGet` and a bare identifier receiver to `LongIdent`, and every
  real call site is the second — a rule written against `DotGet` alone would have
  matched nothing and looked like a clean tree.

- perf: a scan dispatches each file once, across tiers as well as within one. The
  scan resolves each tier's files to check thunks in a PER-TIER dictionary, which
  collapses a file two projects in the same tier both compile but cannot see one
  reached through projects in different tiers — that file got a thunk in each and was
  checked, and emitted, twice. The scan's own summary had been reporting it:
  `checked 211 of 206 registered file(s), unchecked 0`, and `checked 2083 of 2057` on
  a larger tree. The first tier to reach a file now wins it, which is the more
  upstream project, so which options type-check a shared file is deterministic rather
  than "whichever tier ran last".

- obs: a scoped invalidation names the projects it invalidated instead of only
  counting them. `Scoped project change — 2 changed + 14 dependent` said that
  something rewrote two project inputs mid-scan and refused to say which two, while
  holding the paths — they were emitted one line earlier at DEBUG, the level nobody
  runs a long gate at, so recovering them meant re-running the whole gate. Named
  repo-relative, because two projects in different directories can share a `.fsproj`
  name; elided past eight, and the line says that it elided.

- CORRECTION to the `0.10.0-alpha.43` entry below. "a build no longer re-discovers
  the tree it was triggered by" is too strong. Measured since on a second machine:
  of five `project.assets.json` files rewritten during a run, three were byte-identical
  and correctly suppressed by the seeding, and two had genuinely changed and correctly
  invalidated. So the accurate claim is that a restore's byte-identical rewrites no
  longer report every project as changed — which is real, and is not the same as the
  tree no longer being re-discovered. A single scoped invalidation regenerates the
  project model and supersedes an in-flight scan as thoroughly as twenty-three do, so
  narrowing the set does not on its own recover the duplicated pass. What rewrites
  those two projects' inputs mid-run is not yet identified; a gate's own `beforeRun`
  steps have been eliminated as the writer.

## 0.10.0-alpha.43 - 2026-09-22

- perf: a build no longer re-discovers the tree it was triggered by. A cold scan
  emits a change for every registered file, which starts a build, then waits for
  that build to leave Running before the FCS tiers read the `obj/` refs it
  rewrites. The wait is correct and it was not enough: `dotnet restore` rewrites
  every project's `obj/project.assets.json`, the watcher admits those at the
  project tier, and a cold daemon held no prior content for any of them — so each
  was reported changed on the content tracker's no-prior default. The scoped
  invalidation that followed landed WHILE the scan was still blocked on the build
  that provoked it, discarding the model the tiers were about to run against and
  superseding every in-flight check. Measured over a cold scan of 1,868 files,
  80.5% sat at exactly one cancellation and one check and 82.8% paired exactly
  n-for-n; an independent run on another machine over 1,573 files put those at
  84.4% and 86.8%. `observeProjectContent` now seeds each project's assets file
  alongside its `.fsproj` — without the exclude filter, since assets live under
  `obj/` by construction and `Watcher.isProjectAssetsJson` bypasses that same
  filter for the same reason.

- perf: stop retaining background resolutions nothing reads. `FSharpChecker` was
  created with `keepAllBackgroundResolutions = true` while no code in `src/` reads
  symbol uses or semantic classification off a check result, so the retained
  resolutions were pure footprint. A test now scans `src/` for the APIs that would
  consume them, so turning the flag back off cannot silently break a future reader.

## 0.10.0-alpha.42 - 2026-09-22

- core: the self-incompatible guard now sees FCS's GROUP SEPARATOR

## 0.10.0-alpha.41 - 2026-09-22

- core: recovery attempts are serialised per project, so an in-flight restore is
  no longer mistaken for a failed one. `MarkAttempted` is written before the
  restore runs and cleared only once it succeeds, so for the whole duration of a
  restore the mark read "already attempted" — and the scan and the change-batch
  supervisor evaluate the gate CONCURRENTLY on one shared tracker. The loser of
  that race dropped every file of the project from its scan and published the
  generation anyway. Measured in a consuming repository's daemon log: of 38
  `deps still stale` events, 36 had an `auto-restored OK` for the SAME project
  0.0-13.5s later (median 1.1s) and none had one before — the projects were
  restoring, not unrestorable. A concurrent evaluator now waits for the holder and
  re-reads the disk instead of trusting the mark; the uncontended path is
  unchanged.

- core: a project the deps-freshness gate skips now reports its own diagnostic.
  `SkipAlreadyAttempted` drops EVERY file of a project from the scan, and relied on
  the `FailFast` diagnostic from the first recovery attempt still being in the
  ledger — which nothing guarantees, since a re-discovery or any `ClearErrors`
  removes it. Whole projects could therefore leave a scan with nothing said about
  them while the scan published its generation as authoritative. Skipping stays
  (a project whose deps will not restore must not be type-checked against an empty
  reference set); skipping silently does not.

- core: the per-scan metrics record now says where a scan's files went.
  `scan-metrics.jsonl` carried checked, unchecked and registered counts, so a scan
  that covered a third of the tree and completed successfully was indistinguishable
  from one that covered all of it — the missing files left through the
  deps-freshness gate, which drops a whole project's files without touching the
  unchecked count. Records gain `filesSkipped` and, separately, `filesDepsGated`:
  the gated count is broken out because it is the reason that hides a partial scan
  behind a successful one. Records written before these fields still parse, with
  the new counts reading as 0 — the value of this ledger is its accumulated series,
  and a field addition that discarded it would look like an empty history rather
  than an error.

- core: the daemon's checker construction moved to a named `Daemon.createChecker`,
  so the `keepAssemblyContents` capability the analyzers stage depends on is
  pinned by a test rather than left implicit at the construction site. No
  behaviour change: the flags are unchanged.

## 0.10.0-alpha.40 - 2026-09-20

- core: root the rerun synthetic path so it cannot resolve against a deleted cwd
- Drop private-tracker references from comments and docs

## 0.10.0-alpha.39 - 2026-09-18

- core, cli: a superseded scan re-captures its model instead of ending the check

## 0.10.0-alpha.38 - 2026-09-18

- (breaking) `WaitForComplete` waits for EVIDENCE, not for a reported status. The
  `requireVerdict` guard, the 200 ms quiescence window and the `activeVerdictWaits` counter
  are all gone. The wait rests when the host owns no work and something has earned evidence
  for the model it would answer about — a test receipt, an analysis receipt, or a completed
  build failure. A host that observes no model resolves instead of blocking: nothing can
  earn evidence for a model that does not exist, and a green over one is already refused by
  the verdict. `Events.CompletedBuildFailure` and `ICompletedBuildFailureState` are new;
  `PluginWorkOwner.HostSnapshot` gains `CompletedFailures`.

- (breaking) An in-flight verdict wait is a client OBSERVATION, published with the work it
  waits on. `Store.Observe()` takes a lease and `HostSnapshot.ObserverCount` reports it;
  idle-exit and the heartbeat read that instead of a counter kept beside the publication.
  A watcher is not work, so the lease never makes the host busy, and it is released on
  every exit — verdict, timeout, or shutdown cancellation.

- Fixed: the `WaitForComplete` stall detector called a cold discovery WEDGED. Owned work
  with nothing `Running` and no completed dispatch is the signature of a stuck inflight
  count, and also of a scan legitimately inside its deadline. A row whose work runs under a
  finite deadline is now marked `Supervised` (`SupervisedWork` only), and live supervised
  work counts as progress while it is inside that deadline; past it its own deadline
  records the failure and the wedge is named as before. An event fold, which nothing will
  ever time out, is never supervised and is still named.

- Test and analysis evidence are minted by the owner folds and published with the work they
  belong to: `Events.EarnedEvidence` (a completion's run, what it covered in full, and every
  reason it refuses a green), `Events.AnalysisEvidence` for a daemon with no test projects,
  and `HostSnapshot.Evidence` / `.AnalysisEvidence` beside `IsBusy`. `ProjectGraphAccessor`
  gains `ObserveCheckableFiles` (the available model's files and generation). `GetDiagnostics`
  serves `modelReceipts` (`runId`, `modelGeneration`, `refusals`) — additive on the existing
  reply, and omitted entirely when no registered plugin mints evidence. Every scan now seals
  its cohort, including one that dispatched no file, so an analysis-only repository has an
  answer about its model. Breaking for code that constructs `ProjectGraphAccessor`.

- Check results carry the project-model generation they were captured against
  (`FileCheckResult.ModelGeneration`, `BatchChecked.ModelGeneration`; `CheckPipeline`
  leaves it `None`). A scan and a change batch capture the model once discovery is
  settled and publish only while it is still current. A scan admitted during a
  rediscovery waits for it. A scan whose model is replaced fails with the reason
  "invalidated before scan publication". A change batch reruns against the current model
  and keeps its admitted inputs. After 5 superseded attempts it fails ("the project
  model kept changing during the batch"), and its changes run ahead of the next batch. The host work store publishes the model with its
  checkable files, and plugins read it through `ProjectGraphAccessor.ObserveModel`, which a
  `PluginHost` always answers from its own store. Breaking for code that constructs these
  records.

## 0.10.0-alpha.37 - 2026-09-17

- Scans and watcher change batches run under a bounded supervisor (`SupervisedWork`,
  `DebouncedWork`) that publishes into the host work store. `GetScanState`,
  `GetScanGeneration` and `FormatScanStatus` never wait for a scan; in-flight scans and
  batches count as host work (`scan`, `changes`), carry the ambient verdict deadline, run
  in their own child-process scope, and fail their receipts instead of abandoning them.
  `ScanAll` raises the scan's failure, and `ObjectDisposedException` after `Dispose`.
  `ScanSignal.ObserveScan` delivers a failed scan to its `WaitForScan` waiters.

## 0.10.0-alpha.36 - 2026-09-17

- Plugins run on the work owner. An event is outstanding until its state is committed
  (publish, `Finalize`, cache write, receipt); `RegisteredPlugin.DispatchTracked` returns its
  receipt. `PluginCommand.Observe` reads the committed snapshot without waiting. Exclusive
  runs own their key through result commit and tear down their children before retiring.
  `PluginHost` owns dispatch fan-out and preprocessor passes, reads busy/progress/faults from
  one snapshot, and adds `FailedWork` and `FailedOperations`. Breaking: `WorkCycleGenerations`
  is removed; shared starters return `SharedRunStart`; `PluginCtx`/`CommandCtx` gain
  `EnqueueExclusiveIntent`.
- Breaking plugin API: `PluginHandler.CacheKey` receives the committed state
  (`'State -> PluginEvent<'Msg> -> ContentHash option`); `Commands` are
  `PluginCommand.Observe` (reads state, cannot post) or `PluginCommand.Request` (posts,
  never sees state); new `PrepareCommit` field for durable preparation before a new state
  counts. `PluginCommand.invoke` runs a command against an explicit state.

- `Ctrf.tryVerdictReport` validates a CTRF report as verdict evidence and returns the
  opaque `Ctrf.VerdictReport` (read its counts with `VerdictReport.summary`); it is the
  only way to construct one. All six summary counters (`tests`, `passed`, `failed`,
  `pending`, `skipped`, `other`) must be present nonnegative integers, and a clean
  summary (no `failed`, no `other`) must be accounted for by its `tests` rows: one row
  per counted test, every row `passed`, `pending` or `skipped`, and each of those counts
  matching. A red summary stays authoritative without its rows, because a test that threw
  a raw exception is counted but gets none. A clean summary claiming seven tests beside
  one row was previously read as seven passes. `Ctrf.tryReadVerdictReport` and
  `Ctrf.verdictReportsForRun` are the strict counterparts of `tryReadReport` and
  `reportsForRun`, which stay diagnostic.

- Fixed: when `IpcServer.start` returned, its pipe name could still accept connections for
  a moment, so a client probing just after a daemon stopped found a daemon that was not
  there (measured: most of 25 consecutive shutdowns). The server no longer replaces an
  acceptor once shutdown has begun, waits for its acceptors, lets open connections finish
  for up to `IpcServer.ConnectionDrainBound` before closing them, and then waits up to
  `IpcServer.ReleaseBound` until a connection to the name is refused — disposing a pipe
  does not release its listening socket at once.
- Fixed: a `Shutdown` RPC ran the daemon's whole teardown inline on the RPC handler's
  thread (the cancellation continuation was synchronous), so its reply waited on the
  teardown. `RunWithIpc` now continues asynchronously and waits for the IPC server
  without blocking a thread.

- breaking: the daemon now serves its project model to clients.
  `DaemonRpcConfig` gains the required `GetProjectModel: unit -> ProjectModel.Observation`,
  and the `GetDiagnostics` reply carries it as `projectModel` — the versioned
  `fshw-project-model-v1` payload (`ProjectModelWire.payload`) — read at request time
  beside `unchecked` and the statuses. `Daemon.ProjectModel()` exposes the coordinator's
  observation: `Rediscovering` while a discovery attempt is in flight, `Unobserved` before
  any completed, otherwise the classified completed outcome. This is what lets a client
  tell a model mid-rediscovery from a healthy one that selected nothing; before, both
  reached the CLI as the same empty reply.
- Fix: the RPC seam's deadline now covers a callback's synchronous prefix. The timer
  starts before the callback runs, and the callback is scheduled on the thread pool, so
  an RPC body that blocks before returning its Task (a `task { }` runs inline up to its
  first real await) faults with `TimeoutException` instead of holding the caller forever.

## 0.10.0-alpha.35 - 2026-09-16

- A deleted working directory is named once, not reported as a missing file at every call site

## 0.10.0-alpha.34 - 2026-09-16

- new `FsHotWatch.CacheInputs` module for cache-key inputs that live
  outside the judged file. `configChainInputs` collects a walked-up config file (every
  one from the repository root down to the file, repo-relative label, content);
  `editorConfigInputs` is its `.editorconfig` case, moved here from
  `FsHotWatch.Fantomas.FantomasTool`.

- `CheckPipeline.RegisterProject` REPLACES a project's compile-item set on
  re-registration. A file the prior options listed and the new ones do not stops mapping
  to that project, and leaves `GetAllRegisteredFiles` when no other project lists it;
  before, it survived with the project's old options. Daemon discovery was not exposed
  (it calls `PrepareForRediscovery` first), but the public `Daemon.RegisterProject` was.
## 0.10.0-alpha.33 - 2026-09-16

- `ProcessHelper.quoteArg` / `ProcessHelper.splitArgs` — the one
  per-argument quoting rule for a child's `ProcessStartInfo.Arguments` string and its
  inverse. Every builder of a runner arg string (TestPrune's impact filter, the CLI's
  `test-rerun` filter) quotes through it so a spaced value survives as one argument.

## 0.10.0-alpha.32 - 2026-09-16

- `CachePathIdentity.ofPath` names a directory the same with or
  without a trailing separator. `.fshw.json` analyzer paths are written
  `…/bin/Debug/net10.0/`; the separator survived as an empty last segment, the
  portable grammar rejected it, and the analyzers cache key's `analyzer-paths` slot
  silently fell back to the ABSOLUTE path — so no second checkout could hit it even
  once the assemblies were identified by their receipt.

- the box-wide task-cache store is now actually shared between the
  checkouts of one repository. `RepoIdentity.namespaceOf` named the store directory
  `<checkout name>-<digest>`, so every jj workspace had a private directory (65 of
  them for one repository on one box), and `describe` hashed the TEXT of jj's
  relative `.jj/repo` pointer, so workspaces and the default checkout did not even
  agree on the digest. Pointers are now resolved against the directory they live in
  and the label is the repository's own directory name; the tests assert the
  directory, not just the digest. Existing per-checkout directories are orphaned,
  not deleted; the repository-level directory warms once.

## 0.10.0-alpha.31 - 2026-09-15

- Fix: a scan can no longer read an in-flight rediscovery as an empty project model
- Add: a typed project-model observation, so a scan can tell rediscovery from emptiness
- Finish: update SourceLink to fix CVE-2026-62900 restore failure

## 0.10.0-alpha.30 - 2026-09-07

- **`RunOutcome.VerifiedNothing of detail`** — a `Completed` run that
  executed nothing, as a case beside `CompletedRun | FailedRun | TimedOut`. It is
  derived from the verdict: `RunVerdict` carries `NothingVerified: string option`, built
  only by the new `RunVerdict.verifiedNothing detail elapsed` (throws on a blank detail,
  as `create` does on a blank summary), and `RunOutcome.ofCompletedVerdict` is the one
  mapping the host applies on every `Completed` terminal. New `PluginStatus.verifiedNothingNow`
  and `PluginCtxHelpers.completeVerifyingNothing` mirror `completedNow` / `completeWith`.
  The status payload serialises the case as `{"tag":"verifiedNothing","detail":…}`.
  **Removed:** `RunSummary.saysNothingVerified` — the fact is no longer read off the
  summary's words. `RunSummary.nothingVerified` remains, as pure display. The fact lives
  on the verdict rather than as an activity-level outcome override (the
  `CompleteWithTimeout` mechanism) because the task cache stores the verdict and replays
  it as a fresh `Completed`: an override would not survive replay and the replayed run
  would render as a pass. `FileTaskCache` writes the detail as `nothingVerified` on run
  entries and bumps the entry format to 5, so entries written before the field existed
  read as a miss instead of as a verified run.

## 0.10.0-alpha.29 - 2026-09-06

- rework of verdict wall-time attribution: **the daemon records every phase it spends wall time in.**
  New `DaemonPhases` module: a bounded, thread-safe `Ledger` of `PhaseRecord`s
  (`Scope`, `StartedAt`, `Elapsed`, `Detail`), reachable as `PluginHost.Phases`.
  - `Phase.Startup` (process start → IPC pipe listening), `Phase.Discover` (MSBuild
    evaluation, every call), `Phase.Scan kind` (the whole `performScan`: discovery
    admission, build settlement, the FCS tiers), `Phase.Check` (each incremental change
    batch) and `Phase.PluginRun name` — the plugin's WHOLE `Running` → terminal
    interval, recorded by the status agent on every terminal transition, so a run a
    later re-run supersedes stays on the ledger and test-prune's pre-run symbol
    analysis counts.
  - A phase is recorded on EVERY exit (completion, exception, cancellation) through a
    `use`-bound `PhaseHandle`; a snapshot taken mid-phase reports the in-flight phase
    clipped at now and marked `in flight`. Same-scope records at most 250 ms apart
    coalesce into one (the analyzers plugin reports a terminal status per file — ~130
    transitions in seconds — which on the first dogfood run evicted the startup and
    discovery records and left a 33 s hole); the ledger retains 256 records.
  - `GetDiagnostics` serves the ledger as `daemonPhases[]` (`scope`, `startedAt` in
    round-trip UTC, `elapsedMs`, `detail`) beside `statuses`.

- rework of the FSEvents stream-refusal retry: **a native FSEvents stream macOS refuses on EVERY attempt of
  the retry budget fails the watcher closed instead of demoting it to polling.** The
  first landing retried transient refusals (100/300/900 ms) but let a refusal past the
  budget fall into the same `with ex ->` catch-all as any other setup fault, and that
  catch-all's answer is the 1-second content-snapshot poller — so a persistent refusal
  silently produced a daemon watching the repository by polling for its whole lifetime.
  - `FileWatcher.create` on macOS now raises `NativeStreamRefusedPastBudgetException`
    (public; carries a `NativeStartRefusal` record: attempts made, backoff spent,
    macOS's last refusal) when the budget is exhausted. Nothing is left behind: the
    native start runs before any `FileSystemWatcher` is registered, and no polling
    watcher is constructed.
  - The split is structural, not a flag. Driving the native factory through the budget
    yields a `NativeStartOutcome` — `Started` / `RefusedPastBudget` / `Faulted` — and
    the polling fallback is the `Faulted` arm only. `WatcherMode.ContentPolling` now
    means exactly "a non-refusal setup fault": a `FileSystemWatcher` that would not
    start, a callback that would not pin.
  - `NativeStartRetry.none` is a one-attempt budget, so a refusal under it is a refusal
    past the budget.

- `ErrorLedger.Transport` bounds every mirror of the ledger with one
  per-field cap and one response-wide `detail` budget. `DaemonRpcTarget.GetDiagnostics`
  had no cap at all, so a broadly red suite asked it for a reply of `failing entries ×
  captured output` characters — ~45 GB on the measured incident — and it faulted with an
  out-of-memory error at the end of a run that had already succeeded. Entries are
  trimmed, never dropped (the count and severities decide the exit code); an entry whose
  detail the budget could not carry says so. `FileErrorReporter`'s existing cap is now
  the same one.

## 0.10.0-alpha.28 - 2026-09-04

- **the per-file caches are content-addressed, and a store is shared
  between the workspaces of one repository — so a freshly created workspace starts
  warm.** Nothing about WHICH checkout a file was read from reaches a cache key any
  more:
  - Every per-file cache key names its file REPO-RELATIVELY (`CachePathIdentity`),
    across the plugin framework's composite key (which becomes the on-disk entry's
    file name), the format-check merkle (path AND `.editorconfig` labels), the lint
    merkle and the analyzers merkle (including the analyzer directory hash). Two
    checkouts of one repository now mint the SAME key for byte-identical content.
    Each plugin's salt is bumped (`format-check-pinned-tool-v3`, `lint-merkle-v2`,
    `analyzers-merkle-v4`), so entries written under the old absolute-path keys are
    orphaned rather than misread.
  - `CheckCache.getProjectOptionsHashRelativeTo` names in-repo paths relatively in the
    compiler-options hash — the recorded prerequisite for a single shared daemon,
    which would otherwise hold one disjoint compiler snapshot per workspace of
    identical code. Out-of-repo references (the NuGet cache, the SDK) stay absolute:
    they are machine-local, and on one machine they are identical for every workspace.
    `CheckPipeline` takes an optional `repoRoot`; without one the hash is exactly what
    it was.
  - A second, BOX-WIDE store lives outside every checkout, under `$FSHW_CACHE_HOME`
    (else `$XDG_CACHE_HOME/fshw`, else `~/.cache/fshw`), namespaced per REPOSITORY by
    `RepoIdentity` — which reads jj's `.jj/repo` workspace pointer or git's `gitdir:`
    worktree pointer as a directory-layout question, with a per-checkout fallback when
    neither is recognised, so an unknown layout means "no sharing", never "sharing with
    the wrong repository".
  - `CacheResidency` decides, per plugin, which store an entry lives in. It is an
    ALLOWLIST and it fails closed. **Shared:** `format-check`, `lint`, `analyzers` —
    each a pure function of the inputs its key names, each producing diagnostics only.
    **Deliberately NOT shared:** `build` (a cached verdict asserts artifacts a fresh
    checkout has not produced — and its `replayBlockers` gate already refuses such a
    replay), `test-prune` (a cached green asserts a test process that did not run
    here), `coverage` (declares no key) and `file-command` (an arbitrary shell
    command's effects are unmodelled). An unclassified plugin is workspace-local.
  - Entries are PORTABLE, not merely their keys: every file path an entry names is
    stored `repo:`-relative and rebound into whichever checkout reads it back, so a
    replayed finding lands on the right file. A path that cannot be honestly resolved
    here reads as a MISS. Entry format bumped to 4.
- `ITaskCache.Lookup` returns a typed `CacheMissReason` beside the
  result, so a cold start says WHY: `NoEntryForKey`, `InputsChanged [labels]` (the
  merkle inputs that actually differ, named), `InputsNotComparable`, or
  `UnreadableEntry`. Each entry persists the per-label digests of the key that minted
  it, so the diff works against an entry another workspace wrote. `TryGet` is retained
  and is defined in terms of `Lookup`, so the two cannot disagree about hit or miss.
- `FsHwPaths.atomicWriteAllText` gives each write a unique temp name. With a store
  shared between two daemons, two processes can be mid-write to one entry path, and a
  single fixed `.tmp` name let them truncate each other's partial file.

## 0.10.0-alpha.27 - 2026-09-04

- `DaemonOptions` gains `RunMode` — `Watching` (the default: a
  persistent daemon builds its `FileWatcher` exactly as before) or `OneShot`, under
  which daemon construction never reaches watcher construction at all: no native
  FSEvents stream, no `FileSystemWatcher`, no polling fallback, no watcher thread. A
  one-shot host's verdict can therefore no longer fail at `FSEventStreamStart` for a
  stream it would never have read from. Callers building `DaemonOptions` by hand must
  supply the field; `{ DaemonOptions.defaults with ... }` is unaffected.
- `Daemon.WatcherFactory` names the `FileWatcher.create` signature, and the internal
  `createWithWatcherFactory` seam proves the two modes: `OneShot` never invokes the
  factory, `Watching` invokes it once.

## 0.10.0-alpha.26 - 2026-09-04

- a native FSEvents stream macOS transiently refuses is retried with
  bounded backoff (100/300/900 ms) before the polling fallback is chosen, so one refused
  `FSEventStreamStart` no longer demotes the daemon's whole lifetime to 1-second
  content-snapshot polling. Only `MacFsEvents.NativeStreamRefusedException` (the new
  base of `StartFailedException` and `CreateFailedException`, which replaces the
  untyped `FSEventStreamCreate` failure) spends the budget; any other setup fault falls
  back at once, and a healthy start pays no delay.
- `FileWatcher` gains `Mode: WatcherMode` — `NativeEvents` or `ContentPolling of reason`
  — so a caller can tell a recovered native watcher from a polling fallback without
  reading logs. Consumers constructing the record must supply it.
- The `createWithFactories` / `createWithNativeStream` test seams take a
  `NativeStartRetry` (`defaults` or `none`, or a recording one) as their new argument
  after `latencySeconds`.

## 0.10.0-alpha.25 - 2026-09-01

- authoritative daemon and run-once verdict reads now remove late
  findings for renamed-away repository files. Cleanup is revision-conditional, so a
  concurrent report for a recreated same-name file is retained; outside-repository and
  angle-bracket diagnostic keys remain opaque.

## 0.10.0-alpha.24 - 2026-08-31

- chore(deps): rebuild for the synchronized FsHotWatch.Cli dependency release.
## 0.10.0-alpha.23 - 2026-08-31

- Case 1: the daemon now registers the enforcing BuildPlugin path.
  Cached and freshly produced build success cannot outlive missing, older, or
  byte-divergent graph artifacts; generated `bin/`/`obj/` compile items remain excluded
  from the authored-source clock by the "a compile item is not an edit" fix (ADR-015).

- expose bounded daemon cache invalidation over IPC. The live
  task-cache instance clears persisted and in-memory entries without restarting FCS.

## 0.10.0-alpha.22 - 2026-08-30

- fix: propagate `MSBUILDDISABLENODEREUSE=1` through shell and other wrapper
  commands so descendant `dotnet` builds cannot reuse stale MSBuild nodes.

## 0.10.0-alpha.21 - 2026-08-29

- fix: cached test-run replay now synthesizes the `TestRunStarted` lifecycle
  boundary omitted by newly written cache entries. Build deferral therefore
  observes the same active-host lifetime on cache hits as on live test runs and
  cannot rewrite instrumented binaries before the matching completion event.

## 0.10.0-alpha.20 - 2026-08-28

- macOS watcher startup now falls back transactionally to one symlink-safe,
  content-hashed polling watcher when native FSEvents setup fails. The fallback
  covers source/project files, top-level solutions, and configured extra file
  patterns without retaining partially-created FSEvents-backed watchers.

- project discovery now atomically records one completed,
  serialized loader epoch, keeping discovered, Ionide-loaded, FCS-options-mapped,
  and pipeline-registered counts distinct. `WaitForComplete` waits through an
  in-progress clear/load window and rechecks the discovery generation after the
  host settles, so a rediscovery that starts after verdict admission cannot reuse
  stale terminal plugin state. A completed zero-loaded discovery terminates
  immediately with the `LoadProject FAILED` diagnosis instead of waiting out the
  verdict deadline as an empty host.

## 0.10.0-alpha.19 - 2026-08-26

- **`TreeHash.Algorithm` is `fshw-tree-sha256-v3` — the hashed set now covers
  what DECIDES a check, not just its source.** Up to v2 the set was the `src/`+`tests/` walk
  plus `.fshw.json`; everything outside those roots that changes an answer — the coverage
  floors, the analyzer rules, `Directory.Build.props` — contributed nothing, so weakening a
  check left a green earned under the stronger one still reporting `Applies`.
- New module `FsHotWatch.VerdictInputs`, which owns the derivation rule (*a file belongs in
  the tree hash iff changing it can change what a check concludes*) and both halves of its
  application: `toolKnownInputs` (`.fshw.json` plus the root-level toolchain/dependency
  files) and the repo's own `verdictInputs.hashed` / `verdictInputs.notInputs` declarations,
  each entry carrying a required, reviewable reason. A declaration that resolves to no file
  contributes a sentinel entry rather than zero — see `VerdictInputs.AbsentDeclaration`.
- `TreeHash.Tree` gains `DeclaredCount` and `AbsentDeclarationCount`; `TreeHash.Walked` gains
  `AbsentDeclarations` and `DeclaredCount`. Both are additive record fields, so a consumer
  CONSTRUCTING either type must supply them.
- `DepsFreshness`'s dependency-file name list is now sourced from
  `VerdictInputs.DependencyFileNames` rather than restated — "is the restore stale?" and "can
  this file change what a check concludes?" are two questions with one answer.

- **the copy-consistency predicate now lives in core** (`OutputCopyFreshness`),
  which is what makes it reachable from `FsHotWatch.Build`. It had lived only in
  `FsHotWatch.TestPrune.ArtifactFreshness`; the two plugins are siblings over core, so the
  one that owns the build cache could not ask the question that its wedges were actually
  made of. `ArtifactFreshness` now goes through the same rule rather than restating it —
  two implementations of a rule that has to agree is how a gate degrades without anyone
  noticing.
  Two questions, deliberately separate, because the answer decides what a caller may DO:
  `isPending` is MSBuild's own `SkipUnchangedFiles` predicate (same size AND same mtime),
  pure `stat`, and a build provably clears it — so a cache gate may use it. `verdict` is
  the byte comparison, and it is not a substitute: a copy that differs in content while
  matching on size and mtime is one MSBuild skips for ever. Measured on a real
  two-project build — a plain `dotnet build` leaves that destination byte-for-byte as it
  found it, while a copy merely left behind by a refreshed producer is re-emitted and
  comes back with size and mtime equal again.

## 0.10.0-alpha.18 - 2026-08-25

- **BREAKING (API)** `KillOutcome` gains a fourth case, `KillTimedOut of budget: TimeSpan`
  — an exhaustive match will not compile until it is handled. It is deliberately NOT a flavour of
  `KillFailed`: that case is the OS refusing with a reason it can name, this one is the OS answering
  nothing at all inside the teardown budget. Both leave the tree unaccounted for and both fail closed;
  only one has a reason to give. The budget exists because an unbounded teardown is a phase that cannot
  finish, and a phase that cannot finish cannot report a verdict.
- new public surface on `ProcessRegistry` so an unaccounted tree is named rather than
  dropped — the `LeakedTree` record, `reportLeak`, and the registry's `ReportLeak` / `Leaks` members.
  The leak list is append-only: a tree we could not account for is never un-leaked, because nothing
  observed later would distinguish it having died from its pid being reused.

## 0.10.0-alpha.17 - 2026-08-24

- confirm records the check-scoped verdict it already computes — as a PROJECTION when it does not have to escalate

## 0.10.0-alpha.16 - 2026-08-23

- docs: remove three stray diff3 base markers from the changelogs

## 0.10.0-alpha.15 - 2026-08-23

- **a compile item is not an edit** — `ProjectGraph.GetMaxSourceMtime`
  now excludes build output. It folded over MSBuild's whole compile-item list, which
  includes `obj/<cfg>/<tfm>/<Project>.AssemblyInfo.fs`; every design-time evaluation
  regenerates that file and project discovery IS a design-time evaluation, so each
  discovery pass stamped every project's newest "source" after its own freshly-built
  DLL and the artifact gate read an untouched tree as universally stale. Measured over
  the report-only window across ~40 workspaces of a consuming repo: 2090 stale
  findings, 91% within 90 s of an `MSBuild evaluation` pass in the same daemon log.
  The gate stays report-only — the corrected reading has not run against a real
  repository either. See [ADR-015](../../docs/adr-015-a-compile-item-is-not-an-edit.md).
- `SafeWalk` gains `BuildOutputDirs` and `isBuildOutput`. `SourceExcludedDirs` is now
  defined in terms of `BuildOutputDirs`, so the walk TestPrune's `ArtifactFreshness`
  does and the per-path lookup the project graph does answer from one fact rather than
  having been separately taught it. `isBuildOutput` asks RELATIVE to the project
  directory: matching `bin`/`obj` in the absolute path would classify every file of a
  repo checked out under such a directory as output, and the gate would answer FRESH
  forever.

- **BREAKING** — `ErrorLedger.DiagnosticSeverity` gains a `HostAborted` case.
  Every exhaustive match over the severity has to decide it, which is
  the point: it is the third answer — "this did not run because the runner died" —
  alongside `Deferred`'s "this did not run because the build was not ready". Like
  `Deferred` it is never a failure (`ErrorEntry.isFailing` is `false` for it in both
  warn-fail policies); `ErrorEntry.isRunnerAbort` and `ErrorEntry.abortedWithDetail` are
  the reader and the writer.
- `ProcessHelper.TerminatingSignal` + `tryOfExitCode` / `terminatingSignalOf` — tell
  "the program chose this exit code" from "the OS killed it". .NET on Unix reports a
  child terminated by signal N as `128 + N`; the recognised set is a NAMED, closed list
  (SIGKILL, SIGABRT, SIGSEGV, SIGTERM, …) whose numbers mean the same signal on Linux and
  macOS, and which no test runner's chosen exit code can collide with. A timeout answers
  `None` deliberately — it already has its own outcome carrying who killed it.

## 0.10.0-alpha.14 - 2026-08-19

- **BREAKING** — `SafeWalk` now reports what it could not see.
  `enumerateFilesMatching` / `enumerateFiles` / `enumerateFilePaths` are renamed
  `bestEffortFilesMatching` / `bestEffortFiles` / `bestEffortFilePaths`, and two total
  entry points are added: `enumerateEntries` (a lazy `seq<WalkEntry>` — `Found` a file,
  or `Skipped` a directory) and `walk` (a `WalkResult` with `Files` and `Skipped`).
  - Why: an unreadable directory, and a subtree past `MaxDepth`, contributed **zero
    entries** and were invisible to the caller. `ContentHash` goes to real trouble to
    make an unreadable FILE hash to a sentinel — and the walker one level up deleted
    that file from the list before the sentinel could ever be reached, which is the
    "skip the file" answer `ContentHash`'s own header names as failing OPEN.
  - The rename is the point: best-effort is correct for enumeration that only adds work
    (what to watch, what to register), and wrong for anything drawing a conclusion from
    the *absence* of files. The name now says which one you picked.

- **BREAKING** — `TreeHash.Algorithm` is `fshw-tree-sha256-v2`, `TreeHash.Tree` gains
  `SkippedCount`, and `TreeHash.files` returns a `Walked` record rather than a list.
  A directory the walk could not see is hashed as an entry of its own
  (`relPath + "/"` → `ContentHash.UnhashableContent`), so a tree we only partly saw no
  longer hashes like the tree we saw whole. `FileCount` made an *empty* walk visible;
  nothing made a *truncated* one visible.

## 0.10.0-alpha.13 - 2026-08-19

- give the artifact gate a real path, and keep it report-only
- a cache HIT must leave the ledger where a cache MISS leaves it
- a renamed file must not leave findings about a path that is gone

## 0.10.0-alpha.12 - 2026-08-18

- feat: `FsHotWatch.StructureFiles` — THE list of files that decide what is compiled
  (`*.fsproj`, `*.csproj`, and MSBuild's implicit imports `Directory.Build.props`,
  `Directory.Build.targets`, `Directory.Packages.props`), plus `implicitImportsFor`,
  which resolves the ones that apply to a project by MSBuild's own nearest-ancestor rule.
  The list previously existed twice, in the build plugin and in
  test-prune, and the copies disagreed — which is how one cache misses on a structural
  change while the other replays a green over a tree it never saw.

- **BREAKING** — `TestResult.isPassed` is **deleted**. Replaced by
  `TestResult.verdict : TestResult -> ProjectVerdict` (`Verified` | `Refuted` |
  `NothingVerified`) plus the single derived bool `TestResult.verifiedGreen`.
  - Why: `isPassed` answered TRUE for `TestsNoMatch`, so "we ran nothing" was a
    sub-case of "we passed". Every aggregator folding on it was blind to a
    zero-test run by construction and had to remember to re-derive the fact
    separately; of the five that fold over results, three did and two did not — and
    a fifth (the per-symbol pending-verification commit) was found only after the
    first fix, still discharging a symbol's test debt from a project that executed
    zero tests.
  - The migration is the compiler telling you where you were guessing. A fold that
    meant "did this project prove its tests green?" becomes `verifiedGreen`
    (`Verified` only). A fold that meant "is this project a failure to report?"
    must `match` and name `Refuted` — `not verifiedGreen` is deliberately NOT that
    predicate, and the asymmetry is the point.
  - `TestResult.executedTests` now derives from `verdict` rather than re-matching
    the cases; behaviour is unchanged.
  - `TestResult.isNoMatch`, `isDeferred`, `isErrored`, `isTimedOut`,
    `executedAnything`, `noneFiltered` and `RunVerification` are untouched.

## 0.10.0-alpha.11 - 2026-08-17

- feat: **`RunSummary.nothingVerified` — the marker a run uses to say it verified
  nothing**. A run that executed no test still `Completed`, so every
  surface rendered it `✓`: nothing failed, and nothing was checked either. The plugin
  status was sound; the glyph was not.
  - A summary minted through `RunSummary.nothingVerified` reads
    `NOTHING VERIFIED: <detail>`, and `ParsedPluginStatus.verifiedNothing` is the one
    predicate every consumer asks. The fact travels INSIDE the summary string
    deliberately: `summary` is the only field that survives the IPC JSON, `FileTaskCache`
    format 2 and `markCached`'s `" (cached)"` suffix, so no wire or cache-format change
    was needed and there is no default for a daemon/CLI version skew to get wrong.
  - The plugin STATUS deliberately stays `Completed`. Nothing failed, and reporting a
    failure would turn an honest exit 3 (no verdict) into an exit 1 (failures found).
  - Known gap, tracked rather than papered over: this is a marker a plugin *may* set,
    not one it *must*. A plugin that verifies nothing and does not say so still renders
    a `✓`. Making it structural means moving the fact into `RunVerdict.create`, which is
    a wire + cache-format change and is deliberately not bundled into this release.

## 0.10.0-alpha.10 - 2026-08-13

- fix: unblock the release — coverage floor with real headroom, versions rolled back
- Comment audit: cut AI thinking-out-loud from comments

- Comment audit: cut AI thinking-out-loud from comments

## 0.10.0-alpha.8 - 2026-08-12

- fix: **the wedge detector no longer fails a healthy check of a large repo.** It
  compared the set of busy plugin NAMES across polls and called an unchanged set a
  stall. That set does not change while a single plugin drains a long
  `FileChecked` backlog — busy throughout, nothing `Running` — so any drain longer
  than the threshold was reported as `WEDGED`. Measured on a green run of a large
  repo: three uninterrupted minutes in that state, against a five-minute
  threshold.

  It now measures **progress**: `PluginHost.CompletedDispatches()` counts events
  plugins have actually finished, incremented in the same `finally` that releases
  the in-flight count. A drain moves it on every event and can never look stalled;
  a stopped agent never moves it and always does. The distinction is structural
  rather than a tuned threshold.

- feat: **a plugin whose message loop dies now says so** —
  `PluginHost.FaultedPlugins()` and `RegisteredPlugin.Fault`. `WaitForComplete`
  fails immediately naming that plugin, and says the failure is in fshw rather
  than in the tree being checked.

  Liveness is a state, not a quantity: `IsBusy` is `inflightCount > 0`, and one
  integer cannot tell "0 and alive" from "n and dead". So a dead agent could only
  be inferred — from silence, over a threshold, at best five minutes late and at
  worst never. Publishing the fault removes the inference.

- perf: **the wait's 50ms poll no longer does a status round-trip and a
  per-plugin activity copy just to ask "is anything running?"**. The wedge check
  now tests the allocation-free busy predicate first and the expensive question
  last, and the every-10s diagnostic is no longer formatted-then-discarded at the
  default log level. Over an hour-long wait that is ~72,000 avoided round-trips,
  each of which copied every running plugin's activity tail.

- fix: **a forced `Failed` from a dispatch fault now carries a measured elapsed**,
  not a fabricated `TimeSpan.Zero` — the rule `runOne` states about itself. The
  three hand-copied fault paths are one `reportForcedFailure`, so the
  ownership rule that keeps a fault from stomping a live exclusive run's status
  is stated once instead of transcribed three times.

- fix: **a fault in a plugin's dispatch loop no longer wedges `WaitForComplete`
  forever.** `check`/`confirm` could hang with every plugin terminal, nothing
  `Running`, and the wait spinning to its timeout. Three deploys in a downstream
  repo sat on that for an hour each, because `check` gates the deploy preflight.

  The dispatch loop computed `handler.CacheKey event` *outside* the `try/finally`
  that decrements the plugin's in-flight counter. A throw there leaked the
  increment the post had already taken **and** escaped the message loop, which
  stops the `MailboxProcessor` — silently, because nothing subscribed to its
  `Error` event. Every later post then incremented into a mailbox nobody was
  reading. Since a plugin is "busy" exactly when that counter is above zero, a
  dead agent was indistinguishable from a working one, permanently, and both
  satisfaction paths in the wait require no plugin to be busy.

  `safeUpdate` was never a net for this: it wraps `handler.Update` alone, while
  the fault is in the machinery around the handler — the cache-key thunks and the
  cache-replay lookup, which do file I/O and read raw FCS results on the dispatch
  thread.

  A fault is now accounted for (the `finally` still decrements), visible (a forced
  `Failed`, under the same ownership rule as `safeUpdate`, so it cannot stomp a
  live exclusive run's status), and survivable (the loop continues, so the plugin
  keeps serving later events). Plugin agents also subscribe to `agent.Error` as a
  last resort, which `ErrorLedger` and the scan-signal agent already did.

  Field note for anyone diagnosing a similar hang: "nothing running, but plugins
  still BUSY" is *not* by itself a wedge — a healthy run emits it for minutes
  while draining a large `FileChecked` backlog. What identifies a dead agent is a
  plugin that goes **completely silent** while the host still counts it busy.

- chore(deps): **StreamJsonRpc 2.24.92 → 2.25.29; both MessagePack pins removed.**

  The direct `MessagePack` reference here and the repo-wide `Nerdbank.MessagePack` pin
  in `Directory.Build.props` both existed only to lift StreamJsonRpc's transitive floors
  above advisories — GHSA-hv8m-jj95-wg3x (MessagePack LZ4 decompression
  AccessViolation, patched 2.5.301) and GHSA-2cwq-pwfr-wcw3 (Nerdbank.MessagePack
  attacker-controlled stackalloc in `DateTime` decoding, patched 1.1.62). StreamJsonRpc
  2.25.29 asks for `MessagePack [2.5.302, )` and `Nerdbank.MessagePack [1.2.4, )`, both
  above their fixes, so the dependency now carries its own floors and neither pin does
  any work. Removed both: restore resolves 2.5.302 and 1.2.4 transitively with zero
  advisories solution-wide. Dropping the direct reference without the StreamJsonRpc bump
  was checked too, and does not work — it resolves the range floor, `MessagePack
  2.5.198`, which is seven advisories below the fix.

  This also reverses the 3.1.8 bump from earlier in this cycle, which was a worse answer
  than it looked. **FsHotWatch never uses MessagePack**: `Ipc.fs` builds `JsonRpc` over
  a bare `HeaderDelimitedMessageHandler`, which is StreamJsonRpc's default *JSON*
  formatter. The previous entry claimed 43 IPC round-trip tests exercise MessagePack 3.x
  at runtime; they do not — they exercise the JSON path and say nothing about
  MessagePack either way. And because a direct `PackageReference` is a public dependency
  of the published package, it pushed MessagePack 3.x — a breaking rewrite that
  StreamJsonRpc 2.x was not built against — onto every consumer, including any that do
  select the MessagePack formatter. Tracking the 2.x line StreamJsonRpc actually targets
  is both safer for consumers and two fewer pins to maintain.

## 0.10.0-alpha.7 - 2026-08-11

- **BREAKING: `TestRunCompleted.RanFullSuite: bool` is replaced by
  `Verification: RunVerification`, and scope now lives inside the case that ran.**

  The bool had no inhabitant for "this run executed nothing". `true` claimed a suite
  that never ran; `false` claimed an impact-filtering that never happened. So the two
  degenerate lifecycles (the aborted preflight and the "0 affected classes" skip) each
  picked the less harmful lie — one said so in a comment, *"a lie either way"* — and
  `CoveragePlugin`, `FileCommandPlugin` and TestPrune's ledger discharge each bolted
  on a private "…and something actually ran" conjunct to undo it. Three
  reconstructions of one missing state.

  `RunVerification` gains `NothingExecuted` (projects reported, not one ran a test —
  previously indistinguishable from a real run, so `verifiedNothing` answered `false`
  for a run that verified nothing) and `Ran of scope: RunScope`, where
  `RunScope = Partial | FullSuite`. Asking about breadth now requires first
  establishing that something ran, so those conjuncts are deleted rather than
  reworded, and `gateVerdict` takes a `RunScope` it cannot be handed for a run that
  verified nothing.

  **Migration:** `completed.RanFullSuite` becomes
  `RunVerification.ranFullSuite completed.Verification` for the gate-on-full-suite
  question, or match `completed.Verification` when the other cases matter.
  `TestResult.ranFullSuite` is gone — `RunVerification.ofResults` is the single
  derivation.

  **Wire:** the `coverage` token `"ran"` is retired for `"ran-partial"` /
  `"ran-full-suite"`, and `"nothing-executed"` is new. `tryParse` refuses `"ran"`
  rather than inventing the scope it never carried; a version-skewed CLI gets one
  no-verdict, which fails closed.

  **Cache:** entry format 2 → 3 (`testRunCompleted` carries a `verification` token,
  not a `ranFullSuite` bool). Format-2 entries read as a miss and are re-run.

- feat: **`ProcessHelper.runProcessTo` — an output sink fed AS THE CHILD SPEAKS.**
  `runProcess` is unchanged (it is now `runProcessTo None`); the new form takes an
  optional `string -> unit` that receives every chunk on the pump thread, inside the
  same lock as the in-memory capture, so a caller's file and `ProcessOutput.text` can
  never disagree about what was said or in what order. "As it arrives" is the whole
  contract, not a performance note: the returned `ProcessOutcome` only exists for a
  child we outlived, so anything derived from it is unavailable in exactly the case
  where evidence matters most. A sink fed from the final capture would be no sink.
  A **throwing** sink is disabled (once, with a warning) rather than fatal, and never
  touches the pump's own `failure` latch — that latch means "the stream died", and a
  full disk must not downgrade a complete capture to `DrainTimedOut`.
- feat: **`RunLog` — the streamed per-project test-run log**, at
  `.fshw/test-runs/<runId>/<Project>.output.log`, beside that run's CTRF report.
  `AutoFlush`, so bytes are on disk before the close and `tail -f` works on a suite
  that is still running; `FileShare.Read` so a reader can open it mid-flight. Opening
  is best-effort and NEVER throws — failing to open a place to write evidence may not
  fail the run that produced it. `RunLog.Ref` is a DU (`Written of path` /
  `Unavailable of reason`) because `Written` can only be constructed by the code
  holding the open handle: a path in a diagnostic is therefore a path that exists.

- feat!: **`TestResult` gains a `TestsNoMatch` case — "the filter matched no test" is
  now a state, not a string.** It was previously encoded as
  `TestsPassed` carrying a magic `[fshw:no-tests-matched] ` prefix on the output, which
  made "we ran nothing" a *sub-case of* "we passed": `TestResult.isPassed` was true for
  it, and every fold over results had to remember to re-derive the fact with a
  `StartsWith`. Two folds remembered and two did not, which is what produced
  "N passed, 0 failed in N projects" for projects that executed no test. `TestsTimedOut`
  already warned against exactly this — "without grepping the output for a magic prefix"
  — and the next case that needed one got a prefix anyway.
  **`isPassed` is deliberately still TRUE for `TestsNoMatch`.** Per project, a filter
  matching nothing is not that project's failure — an impact selection naming no class
  in some project must leave it passing, or every filtered run goes red. The dishonesty
  was only ever the RUN-level verdict. New: `TestResult.isNoMatch`, which is the
  predicate a run-level fold actually wants.
  Breaking for anyone pattern-matching `TestResult` exhaustively. In this repo the
  compiler named 8 such sites, and each now records an explicit decision at the call
  site rather than a catch-all. Note the honest limit of that enumeration: folds that go
  through `isPassed` are *not* flagged, because `isPassed` remains total and true here —
  the two aggregators that were actually wrong had to be found and fixed by inspection
  (see FsHotWatch.TestPrune's entry). What the case buys is that the fact can no longer
  be lost by forgetting a string comparison, and that every future `match` must decide.
- fix: **a cache entry written before the above is no longer replayed as a genuine pass.**
  Such entries are stored as `"passed"` with the marker embedded in
  their output; read back naively they would claim a project's tests passed when the
  filter had matched none of them — the bug resurrected from a warm cache rather than
  from the code. `FileTaskCache` reconstructs the case from the legacy prefix and strips
  it, so a replayed entry matches what a fresh run produces. The prefix survives only as
  `TestResult.LegacyZeroMatchMarker`, read on that one path and constructed by nothing.
- feat: **`FSHW-VERDICT-001` — a third repo-local convention rule
  (`analyzers/FsHotWatch.Rules`), closing the honest limit named two bullets up.** The
  new case made every `match` decide, but a `forall` over `TestResult.isPassed` still
  type-checks, is still total, and still folds a run in which every project executed
  nothing into a green — which is why the two aggregators that were wrong had to be
  found by hand. The rule names the *fold*: a `Map`/`List`/`Seq`/`Set.forall` whose
  predicate is `isPassed`, pointing at `verificationOf` → `RunVerification` instead. It
  stays quiet on the shapes that are correct — filtering *for* the non-green, any
  per-project use on a single result, and a fold that states the run-level guard beside
  it (TestPrune's cacheable-green gate, which conjoins its `allPassed` with
  `not (allZeroMatchOf …)`). Pinned by positive *and* negative controls, like the other
  two.

- feat: **activity heartbeat.** The daemon rewrites `<repoRoot>/.fshw/heartbeat` —
  Unix epoch seconds, decimal ASCII — every 15s for exactly as long as a run is in
  progress, and **never while idle**. Same contract shape as `daemon.pid`: fshw
  publishes a fact about itself and holds no opinion about who reads it or why.
  Process liveness answers the wrong question (a daemon can be alive and wedged,
  holding something while doing nothing); "is it beating?" answers the right one.
  Absence or unparseable contents means **UNKNOWN, never "stale"** — the file is
  never deleted (a stale timestamp is a stronger signal than absence), writes are
  atomic so no torn read can look like a fresh beat, and a failed beat is logged and
  swallowed rather than killing the daemon. The beat is driven by the inflight-work
  signal (`AnyPluginBusy`, held for the whole lifetime of an exclusive run) plus
  active verdict waits — never by log output — so a test phase that runs for minutes
  in silence keeps beating. The timer wakes every 1s but writes every 15s, so a run's
  first beat lands within a second rather than up to a cadence late.
- fix: heartbeat beats are serialised. A `Timer` fires on its period whether or not the
  previous callback finished, so at a one-second tick under load the callbacks overlapped
  and two beats raced on the single temp file inside the atomic write — the loser's rename
  found its source already consumed. It failed safe (logged and swallowed, next beat
  correct) but cost a beat; a non-blocking gate now keeps beats strictly serial.
- fix: **`%A` no longer truncates diagnostic logs.** `%A` caps sequences at 100
  elements (four for a bare `seq`) and hard-wraps at 80 columns, so a log line built
  with it could not distinguish 101 items from 1,500 and smeared one record across
  many lines. New `StringHelpers.describeMany` always leads with the exact count,
  then a bounded single-line sample.

## 0.10.0-alpha.6 - 2026-08-05

- check/confirm: classify "waiting on build" as Incomplete (exit 2), not a failure (exit 1)

## 0.10.0-alpha.5 - 2026-08-03

- chore(deps): update dev-tools + external dependencies
- chore: trim stale/historical comments to minimal current-state context

## 0.10.0-alpha.4 - 2026-07-22

- chore(deps): bump the transitive `System.Security.Cryptography.Xml` pin 10.0.9 → 10.0.10
  (10.0.9 became affected by GHSA-8q5v-6pqq-x66h / GHSA-23rf-6693-g89p and siblings, high
  severity, patched in 10.0.10).

- fix: **a cached per-file plugin result can no longer replay a stale whole-session
  summary that contradicts the verdict**. The analyzers plugin computed
  its `summary:` line from the whole-session diagnostics map + run counter, but the
  framework cached that terminal status under a *per-file* key whose content hash covers
  only that one file. Fixing a finding in file A rewrote only A's cache entry; every other
  file's entry kept the old "5 findings" summary string, and on the next cache hit
  `tryReplayCache` re-reported it verbatim as the plugin's current status — so `confirm`
  and `verdict.json` rendered "5 findings (cached)" while the diagnostics ledger the
  verdict actually gates on was empty and green. Same defect reached lint (also per-file).
  - The stale state is now **unrepresentable**: a per-file cache entry (`CachedFile*`)
    carries elapsed only — no summary, no timestamp. On replay the summary is *derived*
    from the live diagnostics ledger at report time, inside the same status-lock guard that
    reports it (atomic derive-and-report), so a summary that claims findings the verdict
    can't see cannot occur. Run-level (`File=None`) entries — e.g. Build, whose summary
    carries pass counts that are not in the error ledger — keep replaying their stored
    summary verbatim. The scope rule: *a cache entry may only assert facts derivable from
    its key's scope.*
  - `FileTaskCache` serialization is versioned (format 2); pre-existing on-disk entries in
    the old shape deterministically miss (telemetry counter increments) rather than
    half-parsing. First check per workspace after upgrade is a cold cache — self-healing.
  - Format-check has the same defect but sits on the shared `File=None` path; deliberately
    scoped to a follow-up rather than bundled here. *Closed since* — not by
    the per-plugin "summary is ledger-derived" signal anticipated here, but by scoping
    format-check's own summary to the run its key covers, so the rule below needed no
    weakening. See `docs/adr-014-a-plugin-summary-is-scoped-to-its-cache-key.md`.

## 0.10.0-alpha.3 - 2026-07-15

- fix!: **the task cache can no longer DESTROY the result of a run that actually
  happened.** `PluginFramework` consulted the cache for *every*
  dispatched event, including a plugin's own `Custom` messages — and a `Custom` message is
  not an observation of the world, it is the **delivery of work already done**. Its payload
  is not in the cache key: TestPrune's `cacheKeyFor` reads the `TestRunCompleted` it
  carries only far enough to decide whether the result is *cacheable*, never far enough to
  *identify* it. Two different runs — different run ids, different results, both green —
  therefore collide on one key, and serving the hit **skips the handler**, which is the
  only thing that folds a finished run into plugin state.
  - Observed on an unchanged tree: `fshw confirm` forced the full suite, ran it for 102
    seconds, passed 1965 tests and wrote a complete CTRF report — and the framework
    replayed a cached terminal over the `TestsFinished` carrying it. The plugin never
    learned the run had happened, `test-scope` went on answering *"no tests ran"*, and
    `confirm` refused to give a verdict on evidence it had just spent 102 seconds
    producing.
  - A `Custom` message is now a cache **writer**, never a cache **reader**. The write is
    kept: a Custom window is how the entry the next `BuildCompleted` hits gets minted at
    all. A cache that can destroy evidence is worse than no cache.

- fix: **`Ctrf.tidyRunsDir` can no longer FAULT the run it is cleaning up after.** It
  enumerated the run directory TWICE and applied the SECOND enumeration's count to the
  FIRST enumeration's list (`runDirs |> List.skip (min keepRuns (List.length (runDirs
  …)))`). A run directory appearing between them — a second fshw process, a concurrent
  workspace, a parallel suite finishing its own run — pushed the skip count past the
  list's length, and `List.skip` raised `ArgumentException`, which the enclosing
  `IOException | UnauthorizedAccessException` handler did not catch. It escaped
  best-effort housekeeping that is explicitly documented as *"must never fail the run
  that produced the evidence"*. It now enumerates ONCE, and the catch is widened —
  "must never fail the run" is a promise about all exceptions or it is not a promise.

- fix: **the terminal-status ownership guard is now ATOMIC against a run-slot claim**.
  A design review alleged the shipped guard was
  "a narrowing, not a cure", and it was right about the mechanism: `liveRunOwnsStatus`
  read the run slots under `runSlotsLock` and the caller reported the status *after*
  releasing it. A `RunExclusive` claim landing in that window publishes `Running`, and
  the stale terminal — a cache replay, a `FileChecked` completion, a `safeUpdate`
  crash-net stamp — then lands **on top of the live run**: the "content-free ✓ while
  tests are still running" signature (`started:` with no `elapsed:`) that issue
  exists to make impossible. This reproduces against the real framework.
  - It was **not reachable from any shipped plugin**: every `ctx.RunExclusive` and
    `ctx.ReportStatus` call in all eight plugins is lexically inside `Update`, and the
    agent loop awaits each `Update` before dequeuing the next event — so the check, the
    claim and the report were totally ordered on one logical thread. But `PluginCtx` is
    a record of closures; nothing in the type system confines it to the mailbox. That
    was soundness by **convention**, and any plugin claiming a slot from a `work` async
    or a spawned task — a legal use of the API — reopened the window.
  - The ownership *decision* and the *report* are now one critical section under a new
    per-handler `statusLock`, which `runExclusive` also holds across [claim slot +
    report `Running`]. A terminal therefore either wins the race (published while no run
    is genuinely live) or loses it (the claim is already visible and it is suppressed) —
    never both. Lock order is always `statusLock` → `runSlotsLock` and never the reverse,
    and nothing reachable from `services.ReportStatus` re-enters the framework
    (`PluginHost.setStatus` is a dictionary write plus a non-blocking `MailboxProcessor.Post`),
    so no cycle exists.

- feat!: **the daemon records its own binary identity, so a new CLI can never
  silently talk to an old daemon.** On startup the daemon writes
  `.fshw/daemon.identity` — its assembly version **and a content hash of its binary** —
  before the IPC pipe starts listening. A hash, not just a semver: a locally-repacked
  build can share a version string and differ in content, which is the stale-package problem
  (same version, different bytes) reincarnated as a *process* rather than a package. `DaemonIdentity.compareIdentity`
  is the whole contract, and it fails CLOSED: a daemon whose recorded identity differs
  is stale, and a daemon with **no recorded identity at all** (any build predating this
  handshake) is stale too. The check is therefore **unilateral** — an old daemon needs
  to cooperate in nothing to be found stale, which is what protects the first repin
  after this ships.
  - **BREAKING:** the internal `Daemon` constructor takes its `ProcessRegistry.Registry`
    as a parameter (see below).

- feat: **a wedged plugin is detected, named, and recovered from**.
  A plugin that reported `Running` and has posted no completion past a bound is *by
  definition* wedged. `PluginWedge` now says so on a cadence — `[wedge] analyzers still
  running after 5m (no completion posted; treated as wedged at 1h 5m)` — and past the
  bound it names the wedge, leaves a breadcrumb the next `fshw` command prints, and
  gracefully restarts the daemon down the same `cts.Cancel()` path as `fshw stop`.
  A silent log during a wedge is indistinguishable from a healthy idle daemon; the
  wedge that prompted this was silent for 8h36m.
  - The bound sits **above** the verdict deadline plus grace, so a client blocked on
    `WaitForComplete` still gets its own, more specific `TimeoutException` first, and a
    long-but-live run is never restarted out from under its warm FCS cache.
  - The detector is honest about its own limits: work in flight with *no* plugin
    reporting `Running` past the bound reports that it **cannot tell which plugin** and
    fails closed. It never concludes "healthy" by default.
  - `FSHW_PLUGIN_WEDGE_SEC` overrides the bound. There is deliberately no way to
    configure it off.

- fix: **the daemon reaps the children its plugins spawned — it never did.**
  `ProcessRegistry` is scoped by an `AsyncLocal`, and an `AsyncLocal`
  is only visible to `ExecutionContext`s captured *after* it is set. The daemon
  installed its registry in the `Daemon` **constructor** — by which point the
  `PluginHost` and the scan/change mailboxes already existed. So when the scan mailbox
  dispatched to a plugin, that plugin's `runProcess` resolved **no registry**,
  `ProcessRegistry.track` dropped the child on a silent `| None -> ()`, and `KillAll`
  truthfully reported nothing to kill. Every plugin child — test runners, file-command
  processes — outlived the daemon, reparented to init. Observed on a live daemon:
  `track pid=69166 -> NO REGISTRY (dropped)` / `KillAll: 0 tracked`. The registry is now
  constructed and installed by `createWith` **before anything captures a context**, and
  is passed into the daemon, which makes the correct ordering the only constructible one.
  This is what makes `fshw stop` *and* the wedge self-heal actually reap in-flight
  children instead of orphaning them.

- fix: **`ProcessRegistry.track` warns instead of silently dropping.** A child spawned
  with no registry in scope can never be reaped, so the miss is now logged loudly. A leak
  you cannot see is a leak you cannot fix — the silence above is precisely how this one
  survived.

- feat: **`FsHotWatch.ContentHash` — ONE hasher, ONE fail-closed policy.**
  Three hashers had grown independently, each with its own answer to the only question
  that matters: *what do you hash when you CANNOT READ the file?* There is one safe
  answer — a sentinel that will NOT match the hash of the same file readable — and it
  must be the same everywhere, or a claim can silently cover a file nobody looked at.
  `TreeHash` and the verdict's producer identity both route through it; the daemon's
  binary identity should adopt it on merge.

- feat!: **`FsHotWatch.Ctrf` — ONE DIRECTORY PER RUN.** Reports live in
  `.fshw/test-runs/<runId>/<Project>.ctrf.json`, and nothing else does — so **the
  directory IS the run**. A flat shared pile was unreadable in BOTH directions and both
  directions bit us on the same day: PRESENCE was ambiguous (nine files, and nothing
  saying which belonged to the run you just did — the only way to answer was forensics
  on mtimes), and ABSENCE was ambiguous (an empty listing could mean "no tests ran" —
  the single most important fact an agent can learn — or "cleaned up", or "wrong glob").
  Two capable readers guessed, an hour apart, and both guessed wrong.
  - The run-dir is created BEFORE anything executes, so a run that executed and reported
    nothing leaves an EMPTY DIRECTORY — a stated fact — while a run that never happened
    leaves none at all. **Absence stops being something the reader has to decode.**
  - `reportsForRun` replaces any mtime-window heuristic: membership is DECLARED.
  - `tidyRunsDir` rotates whole RUN DIRECTORIES (newest 10) and purges the older flat
    layout. History is evidence — old runs are rotated, never wiped on start.

- feat: **`FsHotWatch.TreeHash` — the content address of the tree fshw verifies.**
  `TreeHash.compute repoRoot excludePatterns` hashes every file under the discovery roots
  that is not build output, tooling state, or config-excluded — **sources AND
  content/fixture files** — plus `.fshw.json` itself, by CONTENT (never mtime, per
  ADR-008). This is what a verdict is addressed by, so that "a green from a different
  tree" becomes detectable rather than silently reusable. The recipe
  (`fshw-tree-sha256-v1`) is a documented contract: `relPath + NUL + sha256hex(bytes) +
  LF` per file in ordinal path order, SHA-256 over the whole. Fixtures are in the hash on
  purpose — a changed JSON fixture that MSBuild declined to re-copy once let a suite run
  green against the OLD fixture and put a red commit on `main` for hours.

- feat: **`FsHotWatch.Ctrf` — one CTRF reader, and reports that are RETAINED.**
  The summary parser the verdict layer, the flakiness recorder and `.fshw/verdict.json`
  all read a report through, so they cannot disagree about what it says. Plus report
  discovery (`reportsSince` — the reports a given run produced, never "the newest file in
  the directory") and `tidyRunsDir`, which bounds retention to the newest few per project
  and purges the DEAD `.log` format.

- feat: `FsHwPaths.configFile` / `ConfigFileName` — `.fshw.json`'s path, named in one
  place. It is an input to the tree hash, and a second spelling is a way for that to stop
  being true.

- fix!: **a refused `RunExclusive` claim is a value you cannot drop.**
  `PluginCtx.RunExclusive` returned `unit` and silently discarded the work when the
  slot was held. The caller could not tell — so a force-run whose claim was refused
  reported success having executed nothing, and a reply resolved *inside* the dropped
  work never resolved at all. It now returns `RunClaim = Claimed | SlotBusy`, which
  (with `TreatWarningsAsErrors`) the caller must handle: skip with a stated reason, or
  queue. The repo's own `FSHW-CLAIM-001` analyzer rejects `|> ignore`-ing it.
  - **BREAKING:** every `ctx.RunExclusive` call site must handle the returned `RunClaim`.

- fix!: **the framework reports `Running` at the claim**. A launched run
  that nobody can see as `Running` is now unrepresentable: `runExclusive` reports it
  itself. (`CoveragePlugin` shipped exactly that gap — it rendered `✓` while running,
  and because the host's work-cycle generation only advances on a `Running` transition,
  its generation never moved, so `WaitForComplete` could never take its fast path while
  coverage was registered.) The hand-written `ReportStatus(Running)`-before-`RunExclusive`
  pairs are gone.

- fix!: **every terminal carries its verdict; `RunVerdict` refuses to be empty.**
  `Failed` is now `Failed of error * at * verdict: RunVerdict` — the
  error is the *diagnosis*, the verdict is the one-line summary + the measured duration.
  The old shape fell back to `startedAt = at` when no `Running` preceded a `Failed`,
  recording an elapsed of ZERO — i.e. the "`started:` with no `elapsed:`" render that is
  this bug's own diagnostic tell survived on the `Failed` path. `RunVerdict` is now a
  private-field type whose only constructor (`RunVerdict.create`) rejects an
  empty/whitespace summary, so no site — daemon, cache deserializer, CLI, test helper or
  example — can build a content-free `✓`.
  - **BREAKING:** `ReportStatus(Failed …)` takes a verdict; `CompleteWithSummary` and
    `PluginHostServices.SetSummary` are DELETED (the status is the summary channel).
    `PluginCtxHelpers.failedWith` is the counterpart to `completeWith`.

- fix: **terminal-stamp ownership is enforced at the framework's one funnel**, not
  re-implemented per plugin. While an exclusive run is in flight it OWNS
  the plugin's status; any *other* terminal — from a per-file handler, a cache replay, or
  the handler-crash net — is dropped. Previously three hand-written
  `if not (ctx.IsRunning "tests")` guards in TestPrune enforced this for one plugin only,
  keyed by a slot name the framework didn't know: the same duplication class that caused
  the bug. A suppressed terminal is now also barred from the task cache, so it cannot be
  replayed later as a verdict no run produced.

- fix!: **IPC commands get a narrow `CommandCtx` — they can observe and `Post`, never
  launch work.** `PluginHandler.Commands` received the full `PluginCtx`
  and ran on the IPC thread, outside the mailbox and outside the busy accounting — the
  exact capability that caused this bug, and one that had a second live user
  (`coverage-ratchet` rewriting its config file while a check might be reading it).
  `CommandCtx` exposes `RepoRoot` / `Log` / `Post` / `IsRunning` / `ProjectGraph` and
  nothing else, so `Post` is the only expressible way for a command to cause work.
  - **BREAKING:** command handlers take `CommandCtx<'Msg>` instead of `PluginCtx<'Msg>`.

- feat: repo-local convention analyzers (`analyzers/FsHotWatch.Rules`, loaded by
  `check`/`confirm` via `.fshw.json`): `FSHW-CLAIM-001` (a `RunClaim` must never be discarded) and
  `FSHW-CLOCK-001` (no `DateTime.Now` — every daemon timestamp is UTC). Both fire in CI
  and are pinned by positive *and* negative controls.

- fix!: **`Completed` carries its verdict — a guard that cannot say what it measured
  has not measured anything.** `PluginStatus.Completed` is now
  `Completed of at * verdict: RunVerdict` where `RunVerdict = { Summary; Elapsed }`,
  so a plugin physically cannot report "done" without stating what it did and how
  long it took. This kills the manufactured "✓ with `started:` but no `elapsed:`"
  terminal — the signature of a status stamped over a live run — at the type level,
  and collapses the summary side-channel: the host routes `verdict.Summary` into the
  run record, so the status and the history can never disagree.
  - **BREAKING:** every `ReportStatus(Completed …)` site must supply a `RunVerdict`;
    `PluginCtxHelpers.completeWith` now takes the elapsed duration.
  - The run record's elapsed is the verdict's sworn duration (startedAt derived as
    `at - Elapsed`); the old fallback that recorded a ZERO elapsed for a Completed
    with no preceding Running is gone.
  - Cache replay keeps the ORIGINAL verdict and marks it `(cached)`; pre-verdict
    on-disk cache entries are rejected as misses (no evidence to replay).
  - Preprocessor completions now carry a verdict (files checked / rewritten + duration).
- fix!: **a plugin with work in flight is BUSY, full stop — one counter, no hand-off
  gap.** An exclusive `RunExclusive` run now holds a token in the
  SAME `inflightCount` that counts mailbox events, from claim until AFTER its
  completion message is posted. The previous `inflight > 0 || anyRunSlotBusy()`
  composite read two atomics at different instants, and the slot-release →
  completion-post hand-off had a window in which a verdict-waiting `check` could
  observe "at rest" while the run's verdict was still in flight.
- fix: a handler that throws while an exclusive run is in flight no longer stomps a
  forced `Failed` over the live run's `Running` (the run's completion path is
  guaranteed to deliver the earned terminal status); the crash is still logged.
  With no run in flight the forced `Failed` stands, as before.

- feat: `ErrorLedger.ErrorEntry.warningWithDetail` — a Warning-severity entry with a
  detail body, the sibling `errorWithDetail` never had. For conditions that deny a
  clean verdict under the default warn-fail policy without themselves being a failed
  check: the first is a source file the symbol analyser could not read, which leaves a
  hole in the impact graph the gate must not silently paper over.

- fix!: **ONE spawn primitive, bounded at both ends.** There were TWO —
  `runProcessWithTimeout` and `runProcessWithLaunchWatchdog` — and every caller
  except TestPrune used the unsafe one, so the two wedges the watchdog was built
  to close stayed wide open in Build / FileCommand / DepsFreshness / hooks: a
  single blocking `WaitForExit(-1)` that a machine sleep turns into a permanent
  wait, and an UNBOUNDED `Task.WaitAll` drain **on the success path** that never
  returns when a child exits while a GRANDCHILD (an MSBuild node, a Playwright
  driver) still holds the inherited stdout pipe — EOF never comes, and that is
  the 16 h wedge. Both are now collapsed into `ProcessHelper.runProcess`, which
  ALWAYS polls `HasExited` and ALWAYS bounds the post-exit drain.
  - **BREAKING:** `runProcessWithTimeout` and `runProcessWithLaunchWatchdog` are
    gone; `runProcess` takes a `ProcessBounds` instead of a bare `TimeSpan`.
  - `ProcessBounds` is constructed only via `ProcessBounds.streaming` (a child
    whose first byte proves liveness — a test runner) or `ProcessBounds.silent`
    (a child that may print nothing for its whole run — `dotnet build -v q`, a
    buffering `sh -c` wrapper — for which a launch deadline would false-kill a
    healthy slow build, so a finite timeout is the bound). Its fields are
    private, so a call site cannot assemble "no bound at all" out of two
    `InfiniteTimeSpan`s.
- fix!: **`WaitForScan` could reproduce the 8h36m wedge exactly.** It had no
  deadline: `WaitForScanGeneration` raced only daemon *shutdown*, never a clock;
  the CLI passes `-1L` (including on every convergence re-scan); and it is
  `check`'s FIRST step. Any hang inside `performScan` — a Fantomas preprocessor,
  an Ionide design-time evaluation, an FCS check — meant "Scanning…" forever: no
  timeout, no error, no verdict. The deadline is now enforced at the
  `trackedTask` SEAM, so EVERY bracketed RPC is bounded by construction rather
  than one method at a time (bounding them one at a time is how you get the
  second `WaitForScan`). An RPC that bounds itself more precisely —
  `WaitForComplete`, which names the still-running plugins — still wins the race.
- fix!: **the operation watchdog went blind under concurrency — the one thing it
  existed for.** It tracked a SINGLE in-flight op while the IPC server runs three
  acceptors by design: a second `Begin` overwrote the first's record and the
  first `End` erased the second's. Two parallel `fshw check` clients were enough,
  and a genuinely wedged op then heartbeat as `idle` with `WedgeReport() = None`.
  Ops are now keyed by an `OpToken` minted at `Begin` and retired at `End`, and
  the report names the OLDEST overrunning op.
  - **BREAKING:** `Watchdog.Begin` returns an `OpToken`; `Watchdog.End` takes one.
    `WatchdogState.InFlight` is an `InFlightOp list`, not an `InFlightOp option`.
- fix!: **the on-disk FCS check cache was a structural no-op — removed.**
  `FileCheckCache.TryGet` always reconstructed `CheckResults = ParseOnly` (FCS
  types aren't serializable), and `ParseOnly` is exactly what
  `CheckPipeline.tryGetCachedFullCheck` treats as a MISS. It could not hit —
  ever, by construction, on any input — while writing and enumerating a dead JSON
  file per checked file per daemon restart (1,051 measured in one repo). It was
  also the DEFAULT.
  - **BREAKING:** the `FsHotWatch.FileCheckCache` module and the
    `CacheBackendConfig.FileBackend` case are gone, as is
    `detectDefaultCacheBackend`. The default is now `NoCache` — which is what the
    file backend already did, minus the dead I/O. `"cache": "file"` / `"jj"` in
    `.fshw.json` is REJECTED with a loud config warning naming the removal, not
    silently accepted as a setting that does nothing. `"cache": "memory"` is
    unaffected and really does cache.
- fix: the on-disk **task cache grew without bound**. Entries are named
  `{plugin--file}@{contentHash}.json` so "multiple versions coexist", but only
  the entry matching the CURRENT content is reachable (`tryGet` reconstructs the
  exact path), so every edit permanently added a dead sibling: 3,126 files /
  13 MB in a ~1.5-day-old workspace, while `Stats`/`clearFile`/`clearPlugin`
  full-scan the directory. A write now collects its superseded siblings. No LRU —
  an LRU would retain entries that are not merely cold but unreachable.

- fix!: **the daemon can no longer wait forever.** A client-unbounded
  `WaitForComplete` (what `fshw check` issues) used to resolve to
  `TimeSpan.MaxValue` — a literally infinite wait. When a plugin wedged, the
  daemon heartbeat-logged `in-flight WaitForComplete running Ns` indefinitely
  and the gate never returned (observed: 8h36m, silent, no error, no timeout).
  The daemon now always applies a hard deadline (`Ipc.resolveVerdictDeadline`,
  default 60 min, override `FSHW_VERDICT_DEADLINE_SEC`; there is deliberately no
  "infinite" setting). On breach it raises a `TimeoutException` NAMING the
  still-running plugin and its elapsed time, which the CLI renders as a
  diagnostic exit 2 plus the recovery path, instead of hanging.
- fix: `SafeWalk` — a new symlink-safe, depth-bounded directory walker, now THE
  walker for every repo-scale enumeration (`Discovery`, `Watcher`, plus the CLI
  and TestPrune plugin walks). It never descends a symlinked directory, so
  termination is structural. Both `Directory.GetDirectories`-plus-recursion and
  `SearchOption.AllDirectories` follow directory symlinks into cycles: on a
  devenv/nix repo, `.devenv/profile` links into `/nix/store`, whose reachable
  tree has TWO self-loop symlinks in one directory
  (`ncurses-6.6-dev/include/{ncurses,ncursesw} -> .`). That branches — every
  level doubles the path count — so within the kernel's ~32-symlink ELOOP
  envelope there are ~2^32 paths to enumerate (measured with
  `AllDirectories`: 800k+ files in 52s, still climbing). This is what wedged
  the gate.

## 0.10.0-alpha.2 - 2026-07-08

- fix: a compile-item-only `.fsproj` edit no longer wedges the deps-freshness
  gate red. The gate's mtime fast-path read an added/reordered `<Compile>` item
  as a stale restore; on a memory-pressured box where the phantom restore timed
  out, the debounce tracker kept the project pinned Stale (deps RED) on every
  subsequent cycle until the daemon restarted. The mtime probe is now backed by
  a CONTENT signature over ONLY the dependency-declaring inputs — the fsproj's
  `PackageReference` / `ProjectReference` / `Import` / `Sdk` / target-framework
  subset (source items like `<Compile>` are excluded), plus the bytes of every
  governing `Directory.Packages.props` / `Directory.Build.props` / `paket.lock` /
  `paket.dependencies`. A compile-item-only edit leaves that signature unchanged
  so the phantom Stale is recognised and suppressed; a real package-graph change
  still moves it and re-arms recovery. See
  `docs/adr-008-mtime-is-not-a-content-oracle.md`.

## 0.10.0-alpha.1 - 2026-07-05

- feat: `ProcessHelper.runProcessWithLaunchWatchdog` — run a child under a
  **launch-liveness watchdog** that can never block forever. `runProcessWithTimeout`
  bounds only the *total* run via one `WaitForExit`, which is INFINITE for a
  caller that passes no timeout; if the spawned child never becomes a live,
  progressing process — an overloaded box where it never appears, or a machine
  sleep that kills it mid-launch — that wait hangs forever. The watchdog polls
  liveness instead and enforces a bounded *launch* deadline: the window in which
  the child must show its FIRST sign of life (any output, or an exit). Once it
  does, the wait is unbounded again, so a slow-but-progressing suite streaming
  output is never launch-killed — the deadline governs launch, not total
  duration. Only a **stall** (no life within the deadline) kills the tree and
  raises `LaunchStalledException`; a child that EXITS is classified normally by
  its exit code (a nonzero exit with no output is a genuine failing / zero-match
  test, indistinguishable from a spawn-death, so it is never force-aborted). The
  machine-sleep case is closed instead by (a) polling `HasExited` so the exit is
  observed at all, and (b) a **bounded** post-exit drain — an unbounded
  `WaitForExit` blocks forever if a grandchild (an MSBuild/vstest node) inherits
  the stdout pipe and outlives the child, which is the actual 16 h wedge. The
  pure decision (`decideLaunchStep`) and injectable loop
  (`launchWatchdogLoopWith`) are deterministically testable, mirroring
  `waitForDaemonReadyWith`. (QA finding: the launch gap)

## 0.9.0-alpha.1 - 2026-07-03

- fix: a faulted exclusive run (`RunExclusive` build/coverage/tests slot) can no longer strand its plugin in `Running` — the fault branch now forces a terminal `Failed` status, so a client `WaitForComplete` gets a prompt non-zero verdict instead of waiting forever (the fresh-workspace "test run never launches" wedge).
- fix: the idle-exit can no longer fire while a client verdict-wait is in flight — active `WaitForAllTerminal` waits now count as busy via `IdleExit.busyForIdleExit` (previously the daemon shut down mid-`check` after 30 min, dropping the client with a connection error).

## 0.8.0-alpha.34 - 2026-07-02

- feat: `PathFilter.isOutsideRepo` — true when a path resolves outside the repo root (a rooted or `..`-prefixed relative path), e.g. a NuGet-injected `_content` compile item under `~/.nuget`. `isExcludedPath`'s out-of-repo test now shares this check. `PathFilter.isOutsideRepoScoped` lifts it over an optional repo root (`None` = include everything) — the shared predicate the analyzers + lint plugins use for the `includeOutsideRepo` skip.

## 0.8.0-alpha.33 - 2026-06-24

- chore(deps): bump `System.Security.Cryptography.Xml` 10.0.9; suite-wide dependency refresh (version-coupled with the cli/build release).

## 0.8.0-alpha.32 - 2026-06-19

- feat: a new `TestResult.TestsErrored` case (plus `TestResult.isErrored`) for a
  test run that aborted before producing a usable result — not a pass and not a
  failure. The TestPrune gate uses it to surface an honest "errored" diagnostic
  instead of a misleading test failure. Note: exhaustive matches on `TestResult`
  in downstream code now need an arm for it.

## 0.8.0-alpha.31 - 2026-06-17

- docs: README accuracy & early-alpha status-note pass (no functional changes).

## 0.8.0-alpha.30 - 2026-06-16

- feat: `PluginCtx.ProjectGraph` exposes a read-only project-graph accessor
  (`GetAllProjects` / `GetTransitiveDependentProjects` / `GetProjectReferences`
  / `GetCanonicalDllPath`) to plugins. The daemon installs the live graph before
  registering plugins (`PluginHost.SetProjectGraph`); tests and the null-checker
  daemon get a no-op accessor. Enables the TestPrune plugin's dependency-
  fingerprint fanout.

## 0.8.0-alpha.29 - 2026-06-15

- feat: FSEvents watch latency is now configurable (was a hardcoded 50ms).
  `MacFsEvents.create` / `createWithCoalesced` and `FileWatcher.create` take an explicit
  `latencySeconds`, threaded from the new `DaemonOptions.FsEventsLatencySeconds` (default 0.25s).

## 0.8.0-alpha.28 - 2026-06-12

- fix: `ContentDedup` is now scoped per daemon instance, so two daemons sharing a
  machine can no longer poison each other's content-hash cache (a change seen by one
  daemon was wrongly deduplicated as "already seen" by another).
- fix: `PluginHost.setStatus` is non-blocking, closing a latent deadlock where a plugin
  setting its status from an agent thread could stall the host.
- fix: the IPC accept loop now logs faults instead of silently swallowing them, so a
  failing client connection surfaces in the daemon log rather than vanishing.
- fix: `FilePattern.parse` rejects globs it cannot match consistently rather than
  accepting a pattern that would silently never fire.
- refactor: discovery roots now have a single source of truth and the fingerprint honors
  configured excludes, so excluded paths no longer perturb change detection.
- chore: float `FSharp.Compiler.Service` via a `43.*` wildcard so restore resolves the
  latest published 43.x.
- fix(deps): lift transitive `MessagePack` to 2.5.301 (GHSA-hv8m-jj95-wg3x).

## 0.8.0-alpha.27 - 2026-06-11

### Changed

- `DepsFreshness.productionRestoreRunner` now composes a pure, internal `restoreSteps` plan
  with a thin `runRestoreSteps` executor (behavior, ordering, and per-step timeouts unchanged).
  `restoreSteps repoRoot fsproj` returns the ordered list of `RestoreStep` records (`Purpose`,
  `Args`, `WorkingDir`) — `dotnet restore` first, then one `dotnet paket restore --group <g>`
  per group enumerated from the in-scope `paket.lock` (via `paketGroupsFromLock`, falling back
  to `Main` when no lock is found), then `dotnet tool restore` when a `.config/dotnet-tools.json`
  is in scope. Extracting the branchy "which steps, in what order, with what args" decision from
  the process shell-out makes it unit-testable without invoking `dotnet`/`paket`; the
  DepsFreshness.fs coverage floor rose accordingly (macOS line 72→91, branch 46→83).

## 0.8.0-alpha.26 - 2026-06-10

### Changed

- Extracted the post-kill output-drain tail into an internal `ProcessHelper.drainedOrEmpty`
  helper (behavior unchanged). Part of making unit-suite coverage deterministic under machine
  load: the two real-subprocess plugin timeout tests moved to the coverage-excluded integration
  suite and ratchet floors are settled to stable actuals.

## 0.8.0-alpha.25 - 2026-06-10

### Fixed

- Deps-freshness recovery no longer runs a bare `dotnet paket restore`. Bare `paket restore` is paket's full-repo `AllProjects` mode: it walks every project directory (`FindAllProjects`) to inject references, following directory symlinks with no cycle detection. A self-referential symlink loop — e.g. the macOS-SDK `ncurses` links inside a Nix `.devenv` profile — made it recurse forever, wedging the restore until the per-step timeout and failing the deps gate. Recovery now restores **per group** (`paket restore --group <g>`, enumerated from `paket.lock` via the new `paketGroupsFromLock`): passing an explicit group makes paket skip the project-discovery walk while still restoring that group's sources/git-dependencies. Per-project reference injection (for repos using `paket.references`) is already handled by the preceding `dotnet restore <fsproj>` step via `Paket.Restore.targets`' `paket restore --project`.

## 0.8.0-alpha.24 - 2026-06-08

### Performance

- The plugin dispatch loop computes each event's task-cache key once and threads the single value to both the cache lookup (`tryReplayCache`) and the store (`runAndCache`). Previously `cacheKeyFn event` was called twice per dispatch; for BuildPlugin that key is a full content-hash of the project graph, so a cache miss paid two SHA-256 passes per trigger. Threading one value also guarantees the lookup key equals the store key by construction.

### Fixed

- `WaitForComplete` no longer reports a vacuous clean on a cold / never-ran daemon. The daemon-side wait (`waitForAllTerminalCore`) gained a `requireVerdict` guard: on the `WaitForComplete` RPC path (`waitForVerdict`), the host is only considered at rest once at least one plugin has reached a real terminal state (Completed/Failed) — an all-Idle host (registered plugins, nothing run/verified) now keeps blocking until a real verdict instead of resolving immediately via the quiescence leg. All other callers (`RunOnce`/scan-settling via `waitForAllTerminal`) keep the Idle-tolerant behavior so they can never hang on a legitimately never-run plugin.
- Deps-freshness signature is now content-hashed instead of keyed on max dep-file mtime ticks. A preserved-mtime dep-file rewrite (`rsync -a` / `cp -p` / branch-switch over `paket.lock` / `Directory.Packages.props`) previously left the signature byte-identical, so debounced restore recovery never re-armed. `evaluateProject` also gains a content-drift cross-check: an mtime-`Fresh` verdict whose content signature drifted from the last fresh baseline is re-restored rather than silently proceeded. `staleSignature` return type changed `int64 → string`; `RecoveryTracker` gains `HasContentDrifted`/`RecordFreshSignature`. See `docs/adr-008-mtime-is-not-a-content-oracle.md`.
- The daemon's blocking waits (`waitForAllTerminal` and the IPC `WaitForScanGeneration`) now observe the daemon's shutdown `CancellationToken`. Previously, if the daemon was torn down (`fshw stop`, idle-exit, or any `cts.Cancel()`) while an RPC was blocked mid-wait, the wait could resolve cleanly during teardown and the in-flight `check` / `WaitForComplete` / `WaitForScan` RPC would falsely report **success** (or, for in-process callers, hang). The waits now fault with `OperationCanceledException("daemon shutting down")` the moment the shutdown token fires, so the in-flight RPC propagates a failure to the client instead of a false green.

### Changed

- `status`, `WaitForScan`, and the daemon logs now report **live** completeness — registered files minus the ones currently lacking a valid full type-check — instead of a frozen scan-end snapshot. They are computed from the same coverage signal `fshw check` uses, so the `complete:`/`incomplete:` line always agrees with `check` and no longer rots when an incremental edit + re-check fixes a file after the scan finished. Mechanically, `ScanState.ScanComplete` dropped its `total`/`unchecked` snapshot counts (it now only carries `elapsed`); both consumers read one shared `liveCoverage` (registered minus checked) at request time. The rendered string formats are unchanged.

### Added

- feat: `fshw check` now converges on incompleteness instead of reporting it. After the daemon settles, `check` reads diagnostics **and a live coverage signal** (how many registered files currently lack a valid full type-check result). If failures are found it short-circuits to **exit 1** immediately (real problems are reported now, not re-scanned away). If coverage is complete and clean → **exit 0**. If the check is incomplete but otherwise clean, `check` tries to **fix** it: it forces a bounded series of re-scans (up to 3), re-reading coverage each time, and stops early on completion, on a newly-surfaced failure, or when the unchecked count stops shrinking. Only a genuinely un-completable check returns the new **exit 2**. Structurally, the verdict is a total function over an explicit outcome type and coverage is a *required* input: a daemon that doesn't report coverage (old build / parse gap) is treated as `Unknown`, which enters convergence and can never read as a false green 0. The daemon-side signal is a live "checked files" set in `PluginHost` (a full check via `EmitFileChecked` adds a file; a file change via `EmitFileChanged` removes it), exposed over IPC as an `unchecked` field on the check response.

- feat: memory pressure shortens idle-exit (`pressureIdleFloorMin` in `.fshw.json`). When a daemon is already idle-exit-eligible (a `/.workspaces/` checkout in AUTO mode, or an explicit `idleExitMin N`) AND the machine is under memory pressure, the effective idle window is shortened to `min(idleExitMin, pressureIdleFloorMin)` so a tight machine sheds idle daemons fast — a 30-min workspace daemon quits after 2 min idle under pressure. Pressure is the GC's own high-load mark (`GC.GetGCMemoryInfo().MemoryLoadBytes >= HighMemoryLoadThresholdBytes`), re-evaluated each 30s tick (if pressure subsides the full window is restored). The default/main workspace stays **exempt**: pressure only shortens an already-applicable window, it never creates one. Absent → floor at `2` min; `0`/`false` → pressure-shortening disabled; positive `N` → floor at `N` min. This replaces the earlier (unreleased, same-session) `pressureTrimPct` in-place cache-trim, which was reversed before release: trimming kept ~400 MB plus the process resident yet still forced a cold FCS rebuild on the next edit (the file-backed CheckCache survives both trim and quit), so quitting dominates. See ADR-005.

- `ErrorLedger` now accepts an optional `logError: string -> string -> unit` sink
  (defaults to the process-global `Logging.error`/stderr) used when a reporter throws.
  The failure log is emitted on the ledger's MailboxProcessor agent thread, so a
  `Console.Error` capture in tests raced any concurrent `Console.SetError`; the
  injectable sink lets callers (notably tests) observe reporter failures without
  touching process-global console state. No behavior change at the default.
## 0.8.0-alpha.23 - 2026-06-07

- chore: republish so the bundled `fshw` carries the CLI's dead-code schema-probe fix
  (now sourced from TestPrune.Core's public `Database.SchemaVersion`, 4.2.1). Also folds
  in an internal `ProcessHelper` refactor unifying the child-env sanitization lists into
  one `sanitizedChildEnvKeys`. No core API change.

## 0.8.0-alpha.22 - 2026-06-07

- feat: idle-exit — a daemon quits gracefully after a configurable idle period, freeing
  100% of its footprint; the next `fshw` command auto-restarts it (the file-backed check
  cache survives, so the rescan is mostly cache hits). `idleExitMin` in `.fshw.json`:
  absent → AUTO (30 min, but only for `/.workspaces/` checkouts — the default/main
  workspace never auto-quits); `0`/`false` → disabled; positive `N` → `N` min in any
  workspace. See docs/adr-004. (Entry restored 2026-06-07: shipped in alpha.22 but the
  CHANGELOG line was lost in a merge.)
- fix: spawned `dotnet build` (and any other child process) no longer inherits the
  `MSBUILD_EXE_PATH` / `MSBuildExtensionsPath` / `MSBuildSDKsPath` variables that
  Ionide.ProjInfo writes into the daemon's own environment during in-process project
  evaluation. On a multi-SDK machine those leaked vars pinned the child's MSBuild to a
  different (or incomplete) SDK band than the muxer resolved, so the implicit restore
  failed with exit 1 and zero diagnostics — surfacing as the long-standing
  `fshw check --run-once` "Build FAILED / 0 Error(s)" while a plain-shell `dotnet build`
  of the same tree was clean. `ProcessHelper.runProcessWithTimeout` now strips these keys
  before every spawn (same treatment as the arch-specific `DOTNET_ROOT_*` keys);
  caller-supplied overrides still win. See docs/leaked-msbuild-env-bug.md.
- fix: the deps-freshness gate no longer counts .config/dotnet-tools.json as a dependency input — a dotnet-tool bump no longer false-stales every project into restore-recovery/skipped scans

## 0.8.0-alpha.21 - 2026-06-06

- feat: `fshw dead-code` — runs TestPrune's unreachable-symbol analysis against the daemon's .fshw/test-impact.db (same semantics as the standalone test-prune CLI: --entry/--include-tests/--verbose), no DB copying needed.
- feat: the CLI now ships `System.GC.ConserveMemory=9` in its runtimeconfig, cutting the
  daemon's steady memory footprint ~25–40% (benchmarked: settled ~3.0 GB vs 3.9–4.4 GB,
  peak 5.0 vs 5.9–7.8 GB against a 32-project solution) at no scan-speed or diagnostics
  cost. Override per-process with the `DOTNET_GCConserveMemory` env var. Also dropped the
  dead `projectCacheSize` arg (ignored by the TransparentCompiler). See docs/adr-003.
- fix: cold scans no longer silently truncate. A build touching `obj/**/ref/*.dll` could
  cancel in-flight scan checks (`CancelPreviousCheck`); cancelled checks surfaced as
  `None` and were dropped, so a scan could report green with a shrunken diagnostic set.
  The scan now retries cancelled/aborted checks (bounded) and surfaces any still-unchecked
  count as a non-ok `incomplete:` condition in status + the scan log line.
  (Both entries restored 2026-06-07: shipped in alpha.21 but the CHANGELOG lines were lost in a merge.)

## 0.8.0-alpha.20 - 2026-06-05

- chore: bundle FsHotWatch.TestPrune 0.7.0-alpha.19 (clears the FCS check-cache after a
  schema-bump DB recreate, so the symbol graph re-indexes fully instead of staying
  partial). No core API change; republished so the bundled tool ships the fix.

## 0.8.0-alpha.19 - 2026-06-04

- chore: bundle FsHotWatch.TestPrune 0.7.0-alpha.18 (cold-start coverage no longer
  clobbers prior coverage while the symbol graph is still indexing). No CLI API change;
  republished so `dotnet fshw` carries the fix.

## 0.8.0-alpha.18 - 2026-06-04

- chore: bundle the DB-backed coverage plugins (FsHotWatch.TestPrune 0.7.0-alpha.17,
  FsHotWatch.Coverage 0.7.0-alpha.11). No CLI API change; republished so the `fshw`
  tool's bundled plugins carry TestPrune-native single-source coverage.

## 0.8.0-alpha.17 - 2026-06-03

- feat: auto-recovering deps-freshness gate before FCS analysis. When a project's `obj/project.assets.json` is stale relative to its declared deps (a `PackageReference` added without `dotnet restore`, or a half-completed restore), the daemon detects it *before* type-checking, attempts a one-shot `dotnet`/`paket`/`tool restore` to recover automatically, and only if recovery fails reports a single actionable `deps` diagnostic — instead of letting FCS emit a phantom "namespace/type not found" error-storm. Detection and orchestration are pure and unit-tested (`FsHotWatch.DepsFreshness`: `compareFreshness`, `dependencyFiles`, `evaluateProject`, `RecoveryTracker`); each restore step is bounded by a 5-minute timeout so a hung restore fails fast rather than wedging the scan.

## 0.8.0-alpha.16 - 2026-06-02

- feat: TestsDeferred result case — a test project that never ran (apphost not yet produced) is reported as deferred ("waiting on build"), non-passing, instead of a false-green pass; the aggregate verdict/exit code can no longer be green when tests didn't actually run.
- fix: a throwing IErrorReporter no longer yields a false-clean verdict — the ledger self-reports the reporter failure so the verdict/exit code reflects that diagnostics couldn't be recorded.

## 0.8.0-alpha.15 - 2026-05-28

- fix: `FileErrorReporter` caps oversized `message`/`detail` fields before serialization to avoid `System.Text.Json` transcode `OverflowException` (FR `fr-fileerrorreporter-overflow.md`).

## 0.8.0-alpha.14 - 2026-05-26

- feat: daemon auto-refreshes FCS state on `.fsproj` / `obj/project.assets.json` changes — adding a `PackageReference` + `dotnet restore` now resolves without a daemon restart or a `.fs` save (FR `docs/fr-auto-refresh-fsproj-changes.md`). `Watcher.classifyChange` routes `obj/project.assets.json` through `ProjectChanged` (recovers the `.fsproj`-edit-races-`restore` window), and `Daemon.processBatch` re-checks the affected project's source files after re-discovery.
- feat: scoped FCS invalidation — a single project change invalidates only that project plus its transitive dependents (`Daemon.resolveAffectedProjects`), keeping unrelated projects' warm FCS state and cached check results instead of cold-starting the whole solution. Repo-wide changes (`.props`, solution edits, a brand-new project) fall back to full re-discovery.
- feat: `CheckPipeline.PrepareForRediscovery` gained an optional `?clearCheckCache` parameter (default `true`); the scoped project-change path passes `false` to retain unrelated projects' cached check results across re-discovery.

## 0.8.0-alpha.13 - 2026-05-04

- fix: `Daemon.DaemonOptions.FcsSuppressedCodes = None` now resolves to an empty `Set<int>` instead of `Set.ofList [ 1182 ]`; projects that need FS1182 silenced should declare `<NoWarn>FS1182</NoWarn>` in their fsproj
- feat: `Daemon.resolveFcsSuppressedCodes : int list option -> Set<int>` — public helper exposing the option→Set resolution so it is directly testable

## 0.8.0-alpha.12 - 2026-04-29

### Added

- **`FsHotWatch.ErrorLedger.DiagnosticSeverity.order`** — total order on `Error/Warning/Info/Hint` for severity-threshold comparisons.
- **`FsHotWatch.CheckCache.DiagnosticSignature`** record (`StartLine/StartColumn/ErrorNumber/Severity/Message`) and **`hashDiagnosticSignatures`** — extracted from `fcsCheckSignature` so the hashing/sorting logic is unit-testable without a live `FSharpCheckFileResults`.
- **`FsHotWatch.FileTaskCache`** — atomic on-disk writes (write-temp-then-rename) and startup size telemetry logging total entry count and on-disk bytes.
- **`IProjectGraphReader.GetTargetFramework`** + **`ProjectGraph.GetTargetFramework`** — exposes the first `<TargetFramework>` (or first entry of `<TargetFrameworks>`) parsed from each .fsproj at registration time. Avoids re-opening + re-parsing the .fsproj from downstream consumers. **`extractTargetFramework`** is the underlying pure XDocument-taking helper.
- **`IProjectGraphReader.GetCanonicalDllPath`** — returns `<projDir>/bin/Debug/<TFM>/<projectName>.dll` (or `None` when TFM is missing). Centralises the canonical-DLL convention so consumers like `BuildPlugin.verifyArtifactsFresh` don't reinvent the path.
- **`IProjectGraphReader.GetMaxSourceMtime`** — newest `LastWriteTimeUtc` across a project's on-disk source files. Drives mtime-based artifact-freshness checks.

### Removed

- **`FsHotWatch.ProjectDirtyTracker` module.** The dirty-bit handoff between BuildPlugin and TestPrunePlugin is gone — staleness is enforced inline by BuildPlugin's post-build verification, so the heuristic dirty tracker has no consumers. Files using it: `markDirty`, `clearFreshProjects`, `isStaleProject`, the manual-run-tests deadlock workaround. See FsHotWatch.Build / FsHotWatch.TestPrune CHANGELOGs for downstream impact.

### Changed

- **BREAKING — `TestResult` DU widened with `elapsed: TimeSpan`.** All three constructors (`TestsPassed`, `TestsFailed`, `TestsTimedOut`) now carry a per-project wall-clock duration. `FileTaskCache` round-trips it via a new `elapsedSeconds` JSON field; older cached entries that omit the field deserialize as `TimeSpan.Zero` (no recorded duration). Pattern-match callers must add the new bind position. New `TestResult.elapsed` accessor is the recommended way to read it.

### Changed

- **`FsHotWatch.ErrorLedger.fromString`** now returns `DiagnosticSeverity option` instead of throwing on unknown severity strings. Callers that previously caught the exception should match on `None`.
- **`FsHotWatch.CheckCache.fcsCheckSignature`** guards `Unchecked.defaultof<FSharpCheckFileResults>` and other null cases — returns `"full-check-null"` / `"full-check-error"` instead of throwing.
- **`TimestampCacheKeyProvider.GetFileHash`** now hashes file content (SHA-256) instead of metadata (path + size + mtime). Closes a correctness gap where two files with the same size but different bytes (or same bytes with different mtime) would produce the wrong key. The name is preserved for backward compatibility; behavior matches the original "ls-tree merkle hash" design intent that was deferred at module creation.

### Removed

- **`JjCacheKeyProvider`** — was a stub that delegated to `TimestampCacheKeyProvider`. Its only role was as a marker for `Daemon.fs` to wire up `JjScanGuard` via runtime type-test.
- **`FsHotWatch.JjHelper` module** — `JjScanGuard`, `JjScanDecision`, `getWorkingCopyCommitId`, and `getChangedFiles`. The scan-skip-when-commit-unchanged optimization is gone. Plugin caches are content-addressed (post-§2a) and the FCS check-result cache now hashes file content directly; together they make the scan-skip path's marginal benefit negligible while removing the only jj runtime reliance.
- **`Daemon.DaemonOptions.EnableJjScanGuard`** — no longer needed; the option is dropped from the public surface.
- **`DaemonConfig.JjFileBackend`** variant — `"jj"` cache config string is still accepted as a legacy alias and falls back to `FileBackend`.
- **BREAKING — `force` parameter removed from scan API:** `Daemon.ScanAll(?force)` → `ScanAll()`, `DaemonRpcConfig.RequestScan: bool -> unit` → `unit -> unit`, `DaemonRpcTarget.Scan(force)` → `Scan()`, `IpcClient.scan pipeName force` → `IpcClient.scan pipeName`. The flag had been a no-op since `JjScanGuard` was deleted.

### Changed

- **`DaemonConfig.createCacheComponents`** return type went back from `(backend, provider, enableJjScanGuard)` triple to `(backend, provider)` pair (the third element was always paired with the now-removed `JjFileBackend`).
- **`DaemonConfig.detectDefaultCacheBackend`** now always returns `FileBackend` (kept for API compatibility; previously returned `JjFileBackend` when a `.jj/` directory existed).
- **`InitConfig.generateConfig`** signature dropped its `hasJj: bool` parameter.

## 0.8.0-alpha.11 - 2026-04-26

### Added

- **`FsHotWatch.ProcessHelper.isDotnetCommand`** and **`mergeDotnetEnv`** — public helpers that detect a `dotnet`/`dotnet.exe` command basename and merge `MSBUILDDISABLENODEREUSE=1` into its env (unless already set).
- `runProcessWithTimeout` now injects the env automatically for `dotnet` commands. Eliminates orphan `MSBuild.dll /nodemode:1` workers across daemon-spawned builds without per-plugin opt-in. See `docs/msbuild-node-reuse-bug.md`.
- **`FsHotWatch.PluginFramework.PluginCtxHelpers.reportOrClearFile`** — collapses the per-file `if entries.IsEmpty then ClearErrors else ReportErrors` idiom shared across analyzer-style plugins.

## 0.8.0-alpha.10 - 2026-04-25

### Added

- **`FsHotWatch.ProcessHelper.ProcessOutcome` DU** (`Succeeded of output` /
  `Failed of exitCode * output` / `TimedOut of after * tail`) replaces the
  historical `bool * string` return on `runProcessWithTimeout` / `runProcess`.
  Callers pattern-match instead of parsing a magic prefix from the output. Helpers:
  `isSucceeded`, `isTimedOut`, `outputOf`.
- **`FsHotWatch.ProcessHelper.WorkOutcome<'a>` DU** (`WorkCompleted of 'a` /
  `WorkTimedOut of after`) replaces `Result<'a, string>` on `runWithTimeout`.
- **`FsHotWatch.Events.TestResult.TestsTimedOut of output * after * wasFiltered`** —
  new variant distinguishing timeout-killed test runs from regular failures.
  `TestResult.isTimedOut` helper added; existing helpers updated to handle the
  new case. `FileTaskCache` round-trips it under the `"timed-out"` JSON tag.
- **`FsHotWatch.ProcessRegistry`** module — per-daemon, `AsyncLocal`-scoped
  registry of live `Process` handles. `Daemon.Dispose` calls `KillAll` so
  `dotnet fs-hot-watch stop` reaps in-flight test runners (and their playwright
  drivers etc.) instead of leaving orphans that contend with the next start.
  `runProcessWithTimeout` registers spawned children and unregisters in
  `finally`.

### Changed

- **BREAKING:** `runProcessWithTimeout` / `runProcess` return `ProcessOutcome`
  (was `bool * string`).
- **BREAKING:** `runWithTimeout` returns `WorkOutcome<'a>` (was `Result<'a, string>`).
- **BREAKING:** `FsHotWatch.ProcessHelper.TimedOutPrefix` literal removed.
  Pattern-match the new DUs.
- **Plugin status visibility sweep.** Plugins are now responsible for calling
  `ctx.CompleteWithSummary` explicitly at the end of each run; the framework
  no longer derives a summary from the last log line or the longest-running
  subtask. `IActivitySink` / `PluginCtx` gain `UpdateSubtask(key, label)` for
  in-place label updates on a long-lived primary subtask without churning
  state. The compact renderer now shows the `"primary"` subtask's descriptive
  label when present, instead of falling back to the activity tail.

## 0.8.0-alpha.9 - 2026-04-23

### Changed (breaking)

- **Test lifecycle events split into three**: `TestCompleted` is replaced by
  `TestRunStarted` (once per run, with `RunId` + `StartedAt`), `TestProgress`
  (per-group delta with `RunId` + `NewResults`), and `TestRunCompleted` (once
  per run, with final cumulative `Results` + `Outcome`). All three share one
  `RunId` per run. Subscribers that only care about end-of-run state read
  `TestRunCompleted.Results`; subscribers that want per-group progress consume
  `TestProgress` deltas and accumulate locally keyed by `RunId`.
- `PluginEvent` adds `TestRunStarted` / `TestProgress` / `TestRunCompleted`;
  drops `TestCompleted`.
- `SubscribedEvent` / `PluginDispatchEvent` gain matching variants; drop
  `SubscribeTestCompleted` / `DispatchTestCompleted`.
- `PluginCtx<_>` and `PluginHostServices` replace `EmitTestCompleted` with
  `EmitTestRunStarted` / `EmitTestProgress` / `EmitTestRunCompleted`.
- `TestResults` kept as a plain value type for internal TestPrune use; no
  longer dispatched as an event.

### Added

- `TestRunOutcome` DU (`Normal` / `Aborted of reason`). Per-project pass/fail
  lives in `TestRunCompleted.Results` (derivable from `TestResult` values).

### Fixed

- `FileCommandPlugin`'s `afterTests` trigger previously used a superset
  heuristic to detect batch boundaries and would silently skip every run
  after the first when project sets were identical (the dominant case for
  stable configs). Now keyed on `RunId`: fires exactly once per distinct run.

- chore: bump upstream tool versions

## 0.8.0-alpha.8 (2026-04-22)

### Added

- `TaskCache.saltedCacheKey` / `TaskCache.optionalSaltedCacheKey` — cache-key
  builders that fold a per-event salt into the commit-based key. Plugins whose
  cache validity depends on state beyond the commit (e.g. a config file whose
  edits don't change the commit) can salt with a hash of that state. Empty salt
  produces the pre-existing key format, so on-disk cache compatibility is
  preserved.

### Changed

- **BREAKING (IPC)**: `WaitForComplete` RPC now accepts a `timeoutMs: int` argument; `<= 0` means no client-imposed timeout. `DaemonRpcConfig.WaitForAllTerminal` signature changed from `unit -> Task<unit>` to `TimeSpan -> Task<unit>` so clients can pass their own deadline. The daemon's previous hard-coded 30-minute cap no longer applies when the client supplies a timeout.

### Fixed

- `PluginFramework.registerHandler`: when a handler's `Update` throws, the framework now auto-reports `PluginStatus.Failed(ex.Message, now)` in addition to logging. Previously an uncaught handler throw left the plugin in whatever transient status it had reported beforehand (classic case: TestPrune reports `Running`, hits a schema-drifted DB, never transitions further → UI shows "running" forever). This is a structural fix: no plugin author can forget to do it, and no plugin can leave an observable status non-terminal due to an exception inside its handler.

## 0.8.0-alpha.3 (2026-04-18)

### Added

- Project-discovery diagnostics: `Ionide.ProjInfo.IWorkspaceLoader.Notifications` is now
  subscribed during `discoverAndRegisterProjects` so per-project design-time failures
  (e.g. `ProjectNotRestored`, `ReferencesNotLoaded`) are logged instead of silently dropped
- Per-project FCS options dumped to `.fshw/logs/projinfo/<Project>.opts.txt` after every
  discovery pass. Contains source files, `OtherOptions` (incl. `-r:` references), and
  referenced project outputs. Registration log line now includes the `-r:` reference count
- `FSHW_PROJINFO_BINLOG=1` env var enables MSBuild binary-log capture at
  `.fshw/logs/projinfo/binlogs/<project>.binlog` for diffing design-time eval vs `dotnet build`
- `PathFilter` module with shared path filtering utilities:
  - `isGeneratedPath` — checks if a path is inside obj/ or bin/ directories
  - `isExcludedPath` — gitignore-style glob matching via the `Ignore` package (replaces string-contains matching)
  - `loadIgnoreFile` / `collectIgnoreRules` — load .gitignore and .fantomasignore files and combine into a single predicate
  - `IgnoreFilterCache` — caches ignore rules per repo root, auto-reloads when files change on disk
- `excludePatterns` parameter on `Daemon.create` / `Daemon.createWith` — exclude entire project trees from discovery using gitignore-style globs
- `CheckPipeline.RegisterProject` filters out generated files in obj/ and bin/ directories

### Changed

- `Daemon.performScan` takes `BatchContext` instead of 12 individual parameters
- Path filtering across Watcher, CheckPipeline, and Daemon consolidated through `PathFilter` module

### Dependencies

- Added `Ignore` 0.2.1 (gitignore-style pattern matching, same package used by Fantomas)

---

## 0.5.0-alpha.1 (2026-04-12)

### Added

- Enable TransparentCompiler for hash-based deterministic FCS caching (`useTransparentCompiler = true`)
- Parse `#nowarn` directives to suppress FCS TransparentCompiler warnings (workaround for dotnet/fsharp#9796)
- Plugin teardown support in `PluginHandler` (disposes semaphores, CTS, DB handles)

### Changed (Breaking)

- Type safety overhaul: `AbsFilePath`/`AbsProjectPath` single-case DUs replace raw strings; `PluginName` single-case DU with uniqueness check; `ContentHash` wrapper; `CommandOutcome` DU replaces `Succeeded: bool` + `Output: string`; `FileCheckState` DU replaces `CheckResults option`; `AffectedTestsState` DU; `RerunIntent` DU; `Set<SubscribedEvent>` replaces `PluginSubscriptions` bool record; `TaskCacheKey` struct replaces string key; `TestExtensionKind` DU; `CacheClearFilter` DU
- Plugin registration uses `PluginHostServices` record instead of multi-param function
- `Daemon` changed from F# record to class with `internal` constructor
- `IProjectGraphReader` interface decouples `BuildPlugin` from mutable `ProjectGraph`
- `BuildPhase` folds `PendingFiles` into `IdlePhase` (only meaningful when idle)

### Improved

- Extract pure filtering functions from `MacFsEvents` for testability
- `Watcher` accepts injectable `isMacOS` flag for cross-platform testability

### Changed (Breaking)

- `IProjectGraphReader` adds `GetProjectsForFile` method returning `AbsProjectPath list`
- `ProjectGraph.fileToProjects` now stores all projects per file (was `fileToProject` storing one)
- `CheckPipeline.projectOptionsByFile` stores all project options per file (list instead of single)
- New `CheckPipeline.CheckFileWithOptions` method for checking a file with explicit project options
- New `CheckPipeline.GetProjectOptions` method

### Fixed

- Propagate cancellation token into `CheckFileCore` — `CancelPreviousCheck` now actually stops in-flight FCS checks (previously only checked at entry, not around the expensive FCS call)
- Handle shared source files (linked items): a file appearing in multiple projects now triggers re-checks in all projects, not just the last-registered one
- `Daemon` implements `IDisposable` and stops all internal `MailboxProcessor` agents on dispose — agents previously ran indefinitely, keeping processes alive after tests
- `RunWithIpc` races initial scan against cancellation to prevent test-process hangs when `cts` is cancelled during slow `ScanAll`
- Standalone files not in any project now checked via uncovered-files fallback

---

## 0.3.0-alpha.1 (2026-04-08)

Infrastructure and tooling release. No public API changes.

- CLI moved under core's shared tag in `semantic-tagger.json` — CLI now versions and releases together with the core package
- Bump internal tooling: `coverageratchet` 0.10.0-alpha.1, `syncdocs` 0.10.0-alpha.1, `fssemantictagger` 0.10.0-alpha.1, `fsprojlint` 0.7.0-alpha.1

---

## 0.2.0-alpha.1 (2026-04-07)

Packaging and infrastructure release. No public API changes beyond dependency bumps.

- Add MIT license; add SourceLink; replace bespoke scripts with shared NuGet tools and reusable CI workflows
- Bump `TestPrune.Core` 0.1.0-beta.1 → 1.0.1
- Bump `Ionide.ProjInfo` / `Ionide.ProjInfo.FCS` 0.68.0 → 0.74.2
- Bump `FSharp.Data.Adaptive` 1.2.16 → 1.2.26

### Migration from 0.1.0-alpha.3

- Update `TestPrune.Core` dependency to 1.0.1 (check for API changes in that library)
- Update `Ionide.ProjInfo` to 0.74.2 (may affect project loading behavior)
- No FsHotWatch API signature changes

---

## 0.1.0-alpha.3 (2026-03-28 → 2026-04-02)

Severity-aware diagnostics, FCS warning reporting, MSBuild diagnostic parsing.

- **Breaking:** `ErrorLedger.HasErrors()` removed → use `HasFailingReasons(warningsAreFailures: bool)`
- **Breaking:** `ErrorLedger.Count()` removed → use `FailingReasons(warningsAreFailures: bool)` which returns `Map<string, (string * ErrorEntry) list>`
- **Breaking:** `PluginHost.HasErrors()` removed → use `HasFailingReasons(warningsAreFailures: bool)`
- **Breaking:** `PluginHost.ErrorCount()` removed → use `FailingReasons(warningsAreFailures: bool)`
- **Breaking:** IPC method `GetErrors` renamed to `GetDiagnostics` (both server and client)
- **Breaking:** `Daemon.create` gains `fcsSuppressedCodes: int list option` parameter (pass `None` for default — suppresses FS1182)
- **Behavioral change:** FCS now reports all diagnostic severities (Error, Warning, Info, Hidden), not just errors. Warnings will appear in the error ledger. Use `--no-warn-fail` or filter by severity if this is unwanted.
- Add `ErrorEntry.isFailing` helper for severity-aware failure checks

### Migration from 0.1.0-alpha.2

```fsharp
// ErrorLedger: before
ledger.HasErrors()
ledger.Count()

// ErrorLedger: after
ledger.HasFailingReasons(false)       // errors only
ledger.HasFailingReasons(true)        // errors + warnings
ledger.FailingReasons(false)          // get failing entries

// PluginHost: same pattern
host.HasFailingReasons(false)
host.FailingReasons(false)

// IPC client: before
IpcClient.getErrors proxy

// IPC client: after
IpcClient.getDiagnostics proxy

// Daemon.create: add fcsSuppressedCodes parameter
Daemon.create(config, plugins, fcsSuppressedCodes = None)
```

**Behavioral change:** FCS warnings now appear in the error ledger. If your workflow only expected errors, either:
- Pass `warningsAreFailures = false` to `HasFailingReasons`/`FailingReasons`
- Use `--no-warn-fail` CLI flag
- Filter `ErrorEntry` items by severity

---

## 0.1.0-alpha.2 (2026-03-28)

Subcommands, `--run-once` mode, `CommandCompleted` events, build dependencies, config enhancements.

- **Breaking:** `PluginEvent<'Msg>` gains `CommandCompleted of CommandCompletedResult` case — exhaustive matches must handle it
- **Breaking:** `PluginSubscriptions` gains `CommandCompleted: bool` field — direct construction must include it (or use `PluginSubscriptions.none`)
- **Breaking:** `PluginCtx` gains `EmitCommandCompleted: CommandCompletedResult -> unit` field
- **Breaking:** `CachedEvent` gains `CachedCommandCompleted` case
- Add `CommandCompletedResult` type and full event pipeline
- Add `Daemon.RunOnce()` for single-pass in-process mode

### Migration from 0.1.0-alpha.1

```fsharp
// PluginSubscriptions: add CommandCompleted field
{ PluginSubscriptions.none with FileChanged = true; CommandCompleted = false }
```

Handle new union cases in exhaustive matches:
```fsharp
match event with
| FileChanged _ -> ...
| BuildCompleted _ -> ...
| CommandCompleted _ -> ()  // new
// etc.
```

---

## 0.1.0-alpha.1 (2026-03-21)

Initial alpha release.

- Daemon with FSharpChecker warm cache
- File watcher with source/project/solution change detection
- Plugin host with event dispatch and command registration
- IPC server/client over named pipes (StreamJsonRpc)
- Preprocessor pipeline (format-on-save runs before events dispatch)
- Debounced file changes (500ms source, 200ms project)
- ProjectGraph for cross-project dependency tracking
- TaskCache for event deduplication
