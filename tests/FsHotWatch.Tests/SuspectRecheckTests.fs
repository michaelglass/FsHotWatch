module FsHotWatch.Tests.SuspectRecheckTests

// `SuspectRecheck.run` drops the answers the daemon could not trust and checks those
// files again, in this process, so the test evidence the process holds survives. These
// pin the order of its steps and the one condition that stops it.

open System
open System.Threading
open Xunit
open Swensen.Unquote
open FsHotWatch
open FsHotWatch.Events
open FsHotWatch.PluginHost
open FsHotWatch.PluginFramework
open FsHotWatch.SuspectRecheck
open FsHotWatch.Tests.TestHelpers

/// What the ledger holds against each of `files`.
let private heldAgainst (files: string list) =
    files |> List.map (fun file -> file, [ "the daemon's own error" ]) |> Map.ofList

/// Seams that record every call, in order, into `calls`. `suspectBefore` answers the
/// first read of the suspect files and `suspectAfter` every later one.
let private recording
    (calls: ResizeArray<string>)
    (holders: string list)
    (suspectBefore: string list)
    (suspectAfter: string list)
    =
    let reads = ref 0

    let suspects () =
        calls.Add "suspects"
        reads.Value <- reads.Value + 1
        if reads.Value = 1 then suspectBefore else suspectAfter

    { ExclusiveHolders =
        fun () ->
            calls.Add "holders"
            holders
      SuspectFiles = suspects
      StillSuspect = suspects >> heldAgainst
      Drop = fun file -> calls.Add $"drop %s{file}"
      Recheck =
        fun () ->
            async {
                calls.Add "recheck"
                return ()
            }
      AskFresh = fun _ -> failwith "`run` asks only the daemon's own checker" }

[<Fact>]
let ``every suspect file is dropped before the one re-check, and a clean re-check leaves no survivor`` () =
    let calls = ResizeArray()

    let outcome =
        run (recording calls [] [ "/r/A.fs"; "/r/B.fs" ] []) |> Async.RunSynchronously

    test <@ outcome = Outcome.Rechecked([ "/r/A.fs"; "/r/B.fs" ], []) @>

    test <@ List.ofSeq calls = [ "holders"; "suspects"; "drop /r/A.fs"; "drop /r/B.fs"; "recheck"; "suspects" ] @>

[<Fact>]
let ``a file still suspect after the re-check is reported as a survivor`` () =
    let calls = ResizeArray()

    let outcome =
        run (recording calls [] [ "/r/A.fs"; "/r/B.fs" ] [ "/r/B.fs" ])
        |> Async.RunSynchronously

    test <@ outcome = Outcome.Rechecked([ "/r/A.fs"; "/r/B.fs" ], [ "/r/B.fs" ]) @>

[<Fact>]
let ``a suspect answer that first appears during the re-check is not one it dropped, so it is not its survivor`` () =
    let calls = ResizeArray()

    let outcome =
        run (recording calls [] [ "/r/A.fs" ] [ "/r/C.fs" ]) |> Async.RunSynchronously

    test <@ outcome = Outcome.Rechecked([ "/r/A.fs" ], []) @>

[<Fact>]
let ``while an exclusive run is held nothing is dropped and nothing is re-checked`` () =
    let calls = ResizeArray()

    let outcome =
        run (recording calls [ "test-prune" ] [ "/r/A.fs" ] [])
        |> Async.RunSynchronously

    test <@ outcome = Outcome.Refused [ "test-prune" ] @>
    test <@ List.ofSeq calls = [ "holders" ] @>

[<Fact>]
let ``with no suspect file there is nothing to drop and no re-check is started`` () =
    let calls = ResizeArray()

    let outcome = run (recording calls [] [] []) |> Async.RunSynchronously

    test <@ outcome = Outcome.Rechecked([], []) @>
    test <@ List.ofSeq calls = [ "holders"; "suspects" ] @>

// --- a suspect answer never enters the check-result cache ----------------------

let private doesNotMatch (left: string) (right: string) =
    $"The type '%s{left}' does not match the type '%s{right}'"

[<Fact>]
let ``an answer that declares a type incompatible with itself is not cached, so an unchanged file is asked again`` () =
    test <@ not (CheckPipeline.cacheableAnswer [ doesNotMatch "Lib.Domain.Order" "Lib.Domain.Order" ]) @>

    test
        <@
            not (
                CheckPipeline.cacheableAnswer
                    [ "The value or constructor 'x' is not defined."
                      doesNotMatch "Lib.Domain.Order" "Lib.Domain.Order" ]
            )
        @>

[<Fact>]
let ``a clean answer and a genuine mismatch are still cached`` () =
    // POSITIVE CONTROL: refusing to cache every answer would make every scan cold.
    test <@ CheckPipeline.cacheableAnswer [] @>
    test <@ CheckPipeline.cacheableAnswer [ doesNotMatch "int" "string" ] @>

// --- the host names what holds an exclusive run ----------------------------------

type private HolderMsg = | HolderDone

/// A plugin that claims the "tests" key on a build and holds it until `workerGo` is set.
let private holdingHandler (workerGo: ManualResetEventSlim) (claimed: ManualResetEventSlim) =
    { Name = PluginName.create "holder"
      Init = ()
      Update =
        fun ctx state event ->
            async {
                match event with
                | BuildCompleted _ ->
                    match
                        ctx.RunExclusive
                            "tests"
                            (async {
                                claimed.Set()
                                workerGo.Wait()
                                return HolderDone
                            })
                    with
                    | Claimed -> ()
                    | SlotBusy -> failwith "test setup: expected to claim the tests key"
                | _ -> ()

                return state
            }
      Commands = []
      Subscriptions = Set.ofList [ SubscribeBuildCompleted ]
      PrepareCommit = None
      CacheKey = None
      Teardown = None }

[<Fact(Timeout = 60_000)>]
let ``the host names a plugin holding an exclusive run until its result fold commits`` () =
    use workerGo = new ManualResetEventSlim(false)
    use claimed = new ManualResetEventSlim(false)
    let host = PluginHost(Unchecked.defaultof<_>, "/tmp")

    try
        host.RegisterHandler(holdingHandler workerGo claimed)
        test <@ List.isEmpty (host.ExclusiveHolders()) @>

        host.EmitBuildCompleted(BuildSucceeded)
        Assert.True(claimed.Wait(HangWait), "the run must start")
        test <@ host.ExclusiveHolders() = [ "holder" ] @>

        workerGo.Set()
        test <@ waitUntilTrue (fun () -> not (host.AnyPluginBusy())) 10_000 @>
        test <@ List.isEmpty (host.ExclusiveHolders()) @>
    finally
        workerGo.Set()

// --- the automatic re-check a settling check makes -------------------------------

/// How long the scripted fresh checker takes.
let private freshTook = TimeSpan.FromSeconds 2.5

/// `settleSeams`, with what the fresh checker does: the files it answers for, and what the
/// ledger holds after it. `None`: it answers for every file and changes nothing.
let private settleSeamsWithFresh
    (freshSays: (Set<string> * Map<string, string list>) option)
    (calls: ResizeArray<string>)
    (tree: string option)
    (holders: string list list)
    (suspectBefore: string list)
    (suspectAfter: string list)
    =
    let holderReads = ref holders
    let rechecked = ref false
    let askedFresh = ref false

    { Recheck =
        { ExclusiveHolders =
            fun () ->
                match holderReads.Value with
                | [ last ] -> last
                | next :: rest ->
                    holderReads.Value <- rest
                    next
                | [] -> []
          SuspectFiles = fun () -> if rechecked.Value then suspectAfter else suspectBefore
          StillSuspect =
            fun () ->
                match freshSays with
                | Some(_, held) when askedFresh.Value -> held
                | _ -> heldAgainst (if rechecked.Value then suspectAfter else suspectBefore)
          Drop = fun file -> calls.Add $"drop %s{file}"
          Recheck =
            fun () ->
                async {
                    calls.Add "recheck"
                    rechecked.Value <- true
                }
          AskFresh =
            fun files ->
                async {
                    let named = String.concat ", " files
                    calls.Add $"ask fresh %s{named}"
                    askedFresh.Value <- true

                    return
                        { Answered = freshSays |> Option.map fst |> Option.defaultValue (Set.ofList files)
                          Took = freshTook }
                } }
      TreeHash = fun () -> tree
      AwaitQuiet = fun () -> async { calls.Add "await quiet" }
      Log = fun line -> calls.Add $"log %s{line}"
      Reasons = fun () -> Map.empty
      FileReceipt = fun receipt -> calls.Add $"receipt %A{receipt.Rechecked} %A{receipt.Survivors}" }

/// Settle seams over a recording `run`: `holders` answers each exclusive-holder read in
/// turn (the last answer repeats), `suspectsAfter` is what a re-check leaves suspect. The
/// fresh checker agrees with the daemon's own.
let private settleSeams = settleSeamsWithFresh None

/// The outcome when a fresh checker repeats the error the daemon's own checker gave `file`.
let private confirmedRed (files: string list) (file: string) =
    Settled.AskedFresh(
        files,
        [ { File = file
            Own = [ "the daemon's own error" ]
            Fresh = FreshAnswer.Red [ "the daemon's own error" ] } ],
        freshTook
    )

[<Fact>]
let ``a settling check holding suspect entries re-checks them once, settles again, and logs the outcome`` () =
    let calls = ResizeArray()
    let retried = RetriedTrees()

    let outcome =
        settle retried (settleSeams calls (Some "tree-1") [ [] ] [ "/r/A.fs" ] [])
        |> Async.RunSynchronously

    let cleared = Settled.Cleared [ "/r/A.fs" ]
    let logged = "log " + logLine cleared
    test <@ outcome = Some cleared @>
    let receipted = calls |> Seq.filter (fun c -> c.StartsWith "receipt") |> Seq.length
    test <@ receipted = 1 @>
    calls.RemoveAll(fun c -> c.StartsWith "receipt") |> ignore
    test <@ List.ofSeq calls = [ "drop /r/A.fs"; "recheck"; "await quiet"; logged ] @>

[<Fact>]
let ``a tree gets one automatic re-check, so an answer that stays suspect is not retried again`` () =
    let calls = ResizeArray()
    let retried = RetriedTrees()
    let seams = settleSeams calls (Some "tree-1") [ [] ] [ "/r/A.fs" ] [ "/r/A.fs" ]

    let first = settle retried seams |> Async.RunSynchronously
    let second = settle retried seams |> Async.RunSynchronously

    test <@ first = Some(confirmedRed [ "/r/A.fs" ] "/r/A.fs") @>
    test <@ second = None @>
    test <@ calls |> Seq.filter ((=) "recheck") |> Seq.length = 1 @>
    // One fresh checker per tree, too.
    test <@ calls |> Seq.filter ((=) "ask fresh /r/A.fs") |> Seq.length = 1 @>

[<Fact>]
let ``a different tree gets its own re-check`` () =
    let calls = ResizeArray()
    let retried = RetriedTrees()

    settle retried (settleSeams calls (Some "tree-1") [ [] ] [ "/r/A.fs" ] [ "/r/A.fs" ])
    |> Async.RunSynchronously
    |> ignore

    let other =
        settle retried (settleSeams calls (Some "tree-2") [ [] ] [ "/r/A.fs" ] [])
        |> Async.RunSynchronously

    test <@ other = Some(Settled.Cleared [ "/r/A.fs" ]) @>
    test <@ calls |> Seq.filter ((=) "recheck") |> Seq.length = 2 @>

[<Fact>]
let ``with nothing suspect no tree is claimed and nothing is scanned`` () =
    let calls = ResizeArray()
    let retried = RetriedTrees()

    let outcome =
        settle retried (settleSeams calls (Some "tree-1") [ [] ] [] [])
        |> Async.RunSynchronously

    test <@ outcome = None @>
    test <@ calls.Count = 0 @>
    // The tree's one re-check is still available for a later settle that needs it.
    test <@ retried.TryClaim "tree-1" @>

[<Fact>]
let ``a tree that cannot be read is not re-checked, since its one re-check could not be counted`` () =
    let calls = ResizeArray()

    let outcome =
        settle (RetriedTrees()) (settleSeams calls None [ [] ] [ "/r/A.fs" ] [])
        |> Async.RunSynchronously

    test <@ outcome = None @>
    test <@ not (calls.Contains "recheck") @>

[<Fact>]
let ``a held exclusive run is waited for, never interrupted, and the re-check runs after it`` () =
    let calls = ResizeArray()

    let outcome =
        settle (RetriedTrees()) (settleSeams calls (Some "tree-1") [ [ "test-prune" ]; [] ] [ "/r/A.fs" ] [])
        |> Async.RunSynchronously

    test <@ outcome = Some(Settled.Cleared [ "/r/A.fs" ]) @>
    // The wait comes first; nothing is dropped while the run holds its key.
    test <@ List.ofSeq calls |> List.take 3 = [ "await quiet"; "drop /r/A.fs"; "recheck" ] @>

[<Fact>]
let ``a host that never releases its exclusive runs is waited for a bounded number of times`` () =
    let calls = ResizeArray()

    let outcome =
        settle (RetriedTrees()) (settleSeams calls (Some "tree-1") [ [ "test-prune" ] ] [ "/r/A.fs" ] [])
        |> Async.RunSynchronously

    test <@ outcome = Some(Settled.Refused [ "test-prune" ]) @>
    test <@ calls |> Seq.filter ((=) "await quiet") |> Seq.length = MaxExclusiveWaits @>
    test <@ not (calls.Contains "recheck") @>

[<Fact>]
let ``a survivor is asked of a fresh checker, and its clean answer leaves no survivor`` () =
    let calls = ResizeArray()
    let files = [ "/r/A.fs"; "/r/B.fs" ]

    let outcome =
        settle
            (RetriedTrees())
            (settleSeamsWithFresh
                (Some(Set.singleton "/r/B.fs", Map.empty))
                calls
                (Some "tree-1")
                [ [] ]
                files
                [ "/r/B.fs" ])
        |> Async.RunSynchronously

    test
        <@
            outcome = Some(
                Settled.AskedFresh(
                    files,
                    [ { File = "/r/B.fs"
                        Own = [ "the daemon's own error" ]
                        Fresh = FreshAnswer.Clean } ],
                    freshTook
                )
            )
        @>

    test <@ outcome |> Option.map Settled.survivors = Some [] @>
    // Only the survivor is asked again, once the re-check has settled, and what it left is
    // read once that has settled too.
    test
        <@
            List.ofSeq calls |> List.take 6 = [ "drop /r/A.fs"
                                                "drop /r/B.fs"
                                                "recheck"
                                                "await quiet"
                                                "ask fresh /r/B.fs"
                                                "await quiet" ]
        @>

[<Fact>]
let ``a file the re-check cleared is not asked of a fresh checker`` () =
    let calls = ResizeArray()

    settle (RetriedTrees()) (settleSeams calls (Some "tree-1") [ [] ] [ "/r/A.fs" ] [])
    |> Async.RunSynchronously
    |> ignore

    test <@ calls |> Seq.exists (fun call -> call.StartsWith "ask fresh") |> not @>

[<Fact>]
let ``a survivor the fresh checker gave no answer for stays a survivor, and is not said to be confirmed`` () =
    let calls = ResizeArray()

    let outcome =
        settle
            (RetriedTrees())
            (settleSeamsWithFresh
                (Some(Set.empty, heldAgainst [ "/r/A.fs" ]))
                calls
                (Some "tree-1")
                [ [] ]
                [ "/r/A.fs" ]
                [ "/r/A.fs" ])
        |> Async.RunSynchronously

    test <@ outcome |> Option.map Settled.survivors = Some [ "/r/A.fs" ] @>

    test
        <@
            match outcome with
            | Some(Settled.AskedFresh(_, [ compared ], _)) -> compared.Fresh = FreshAnswer.NoAnswer
            | _ -> false
        @>

[<Fact>]
let ``a run that starts after the re-check and never ends leaves the survivor standing, unasked`` () =
    let calls = ResizeArray()

    let outcome =
        settle (RetriedTrees()) (settleSeams calls (Some "tree-1") [ []; [ "test-prune" ] ] [ "/r/A.fs" ] [ "/r/A.fs" ])
        |> Async.RunSynchronously

    test <@ outcome = Some(Settled.FreshRefused([ "/r/A.fs" ], [ "/r/A.fs" ], [ "test-prune" ])) @>
    test <@ calls |> Seq.exists (fun call -> call.StartsWith "ask fresh") |> not @>

[<Fact>]
let ``the log line names every file re-checked, and both checkers' answers for every survivor`` () =
    let clean = logLine (Settled.Cleared [ "/r/A.fs"; "/r/B.fs" ])

    test
        <@
            clean.Contains "/r/A.fs"
            && clean.Contains "/r/B.fs"
            && clean.Contains "no survivor"
        @>

    let compared fresh =
        { File = "/r/B.fs"
          Own = [ "fcs line 121: list is not seq" ]
          Fresh = fresh }

    let line fresh =
        logLine (Settled.AskedFresh([ "/r/A.fs"; "/r/B.fs" ], [ compared fresh ], freshTook))

    let cleared = line FreshAnswer.Clean
    test <@ cleared.Contains "/r/A.fs" && cleared.Contains "/r/B.fs" @>
    test <@ cleared.Contains "fcs line 121: list is not seq" @>
    test <@ cleared.Contains "a fresh checker (2.5s) reported nothing" @>
    test <@ cleared.Contains "no survivor" @>

    let red = line (FreshAnswer.Red [ "fcs line 7: another error" ])

    test
        <@
            red.Contains "fcs line 121: list is not seq"
            && red.Contains "fcs line 7: another error"
        @>

    test <@ red.Contains "1 survivor(s), still suspect: /r/B.fs" @>

    test <@ (line FreshAnswer.NoAnswer).Contains "gave no answer" @>

    let refused = logLine (Settled.Refused [ "test-prune" ])
    test <@ refused.Contains "test-prune" @>

    let freshRefused =
        logLine (Settled.FreshRefused([ "/r/A.fs" ], [ "/r/A.fs" ], [ "test-prune" ]))

    test <@ freshRefused.Contains "/r/A.fs" && freshRefused.Contains "test-prune" @>

// --- a diagnostic-only red in a file the change did not touch ------------------------

let private failing (entries: (string * string) list) =
    entries
    |> List.groupBy fst
    |> List.map (fun (file, entries) ->
        file,
        entries
        |> List.map (fun (_, plugin) ->
            plugin,
            ({ Message = "an error"
               Severity = ErrorLedger.DiagnosticSeverity.Error
               Line = 1
               Column = 1
               Code = None
               Detail = None }
            : ErrorLedger.ErrorEntry)))
    |> Map.ofList

let private neverEdited (_: string) = false

[<Fact>]
let ``a diagnostic red in a file the daemon saw no edit to is selected, whichever diagnostic plugin raised it`` () =
    let reds =
        failing
            [ "/r/A.fs", "fcs"
              "/r/B.fs", "analyzers"
              "/r/C.fs", "lint"
              "/r/D.fs", "fcs-internal" ]

    test <@ diagnosticOnlyReds reds neverEdited = [ "/r/A.fs"; "/r/B.fs"; "/r/C.fs"; "/r/D.fs" ] @>

[<Fact>]
let ``a diagnostic red in an edited file is a finding about the change and is not selected`` () =
    let reds = failing [ "/r/A.fs", "fcs"; "/r/B.fs", "fcs" ]
    test <@ diagnosticOnlyReds reds (fun file -> file = "/r/A.fs") = [ "/r/B.fs" ] @>

[<Fact>]
let ``a diagnostic red beside any other kind of red is not diagnostic-only, so nothing is selected`` () =
    // Positive control for the same map without the build red: see the first test above.
    let reds = failing [ "/r/A.fs", "fcs"; "/r/B.fs", "build" ]
    test <@ List.isEmpty (diagnosticOnlyReds reds neverEdited) @>

[<Fact>]
let ``a ledger key that is not a file is not selected, since it has no answer to drop`` () =
    test <@ diagnosticOnlyReds (failing [ "<scan>", "analyzers"; "/r/A.fs", "fcs" ]) neverEdited = [ "/r/A.fs" ] @>

// --- receipts ------------------------------------------------------------------------

[<Fact>]
let ``a settled re-check files one receipt naming each file, why it was re-checked, and what survived`` () =
    let calls = ResizeArray<string>()
    let receipts = ResizeArray<Receipt>()

    let seams =
        settleSeams calls (Some "tree-1") [ [] ] [ "/r/A.fs"; "/r/B.fs" ] [ "/r/B.fs" ]

    settle
        (RetriedTrees())
        { seams with
            Reasons = fun () -> Map.ofList [ "/r/A.fs", Reason.FcsInternal ]
            FileReceipt = receipts.Add }
    |> Async.RunSynchronously
    |> ignore

    test
        <@
            List.ofSeq receipts = [ { Tree = "tree-1"
                                      Rechecked = [ "/r/A.fs", Reason.FcsInternal; "/r/B.fs", Reason.DiagnosticOnly ]
                                      Survivors = [ "/r/B.fs" ] } ]
        @>

[<Fact>]
let ``a re-check refused by a held run files no receipt`` () =
    let calls = ResizeArray<string>()
    let receipts = ResizeArray<Receipt>()

    let seams =
        settleSeams calls (Some "tree-1") [ [ "tests" ] ] [ "/r/A.fs" ] [ "/r/A.fs" ]

    settle
        (RetriedTrees())
        { seams with
            FileReceipt = receipts.Add }
    |> Async.RunSynchronously
    |> ignore

    test <@ receipts.Count = 0 @>

[<Fact>]
let ``a receipt survives the process that filed it, read back by tree, repo-relative`` () =
    withTempDir "suspect-receipt" (fun root ->
        let openStore () =
            OutcomeStore.Store(
                { Root = System.IO.Path.Combine(root, "store")
                  Ttl = OutcomeStore.defaultTtl
                  MaxBytes = OutcomeStore.defaultMaxBytes
                  Log = ignore }
            )

        let repo = System.IO.Path.Combine(root, "repo")
        let file = System.IO.Path.Combine(repo, "src", "A.fs")

        Receipt.file
            (openStore ())
            "fshw-test"
            repo
            { Tree = "tree-1"
              Rechecked = [ file, Reason.DiagnosticOnly ]
              Survivors = [ file ] }

        // A new store over the directory is what a restarted daemon or the CLI opens.
        test
            <@
                Receipt.read (openStore ()) "tree-1" = Some
                    { Tree = "tree-1"
                      Rechecked = [ "src/A.fs", Reason.DiagnosticOnly ]
                      Survivors = [ "src/A.fs" ] }
            @>

        test <@ Receipt.read (openStore ()) "another-tree" = None @>)

[<Fact>]
let ``a receipt reads back as written through its json, whichever reason and however many files`` () =
    let receipts: Receipt list =
        [ { Tree = "t"
            Rechecked = [ "a.fs", Reason.FcsInternal; "b.fs", Reason.DiagnosticOnly ]
            Survivors = [ "b.fs" ] }
          { Tree = "t"
            Rechecked = []
            Survivors = [] } ]

    for receipt in receipts do
        test <@ Receipt.tryOfJson (Receipt.toJson receipt) = Some receipt @>

[<Theory>]
[<InlineData("""{}""")>]
[<InlineData("""{"tree":"t","rechecked":3,"survivors":[]}""")>]
[<InlineData("""{"tree":"t","rechecked":[{"file":"a.fs","why":"a-reason-from-another-version"}],"survivors":[]}""")>]
[<InlineData("""{"tree":"t","rechecked":[{"file":3,"why":"diagnostic-only"}],"survivors":[]}""")>]
let ``a receipt this build cannot read is no receipt`` (text: string) =
    test <@ Receipt.tryOfJson (System.Text.Json.Nodes.JsonNode.Parse text) = None @>

[<Fact>]
let ``a store holding no receipt for the tree, or none with outputs, answers none`` () =
    withTempDir "suspect-receipt-none" (fun root ->
        let store =
            OutcomeStore.Store(
                { Root = root
                  Ttl = OutcomeStore.defaultTtl
                  MaxBytes = OutcomeStore.defaultMaxBytes
                  Log = ignore }
            )

        test <@ Receipt.read store "unknown" = None @>

        // A record under the key that carries no outputs names nothing to cite.
        store.Record(
            OutcomeStore.Record.ofAction
                (ActionKey.create "suspect-recheck" [ "tree", "bare" ])
                "suspect-recheck"
                OutcomeStore.Outcome.Pass
                "fshw-test"
                root
                DateTimeOffset.UtcNow
        )
        |> ignore

        test <@ Receipt.read store "bare" = None @>)
