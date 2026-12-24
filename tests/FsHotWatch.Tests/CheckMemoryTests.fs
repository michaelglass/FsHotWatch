module FsHotWatch.Tests.CheckMemoryTests

open System
open System.Collections.Concurrent
open System.Threading
open Xunit
open Swensen.Unquote
open FsHotWatch
open FsHotWatch.CheckMemory
open FsHotWatch.Tests.TestHelpers

let private oneGb = 1073741824L

let private megabytes (n: int64) = n * 1024L * 1024L

/// A gate at `bound` over a heap size the test sets, with what it logged and released.
let private gateAt (bound: int64) (release: int64 ref -> unit) =
    let heap = ref 0L
    let log = ConcurrentQueue<string>()

    let gate =
        Gate(
            bound,
            (fun () -> release heap),
            { Heap = fun () -> Volatile.Read &heap.contents
              Collect = fun () -> async.Return()
              Log = log.Enqueue }
        )

    gate, heap, log

/// Runs on this thread until it has to wait, so a check that is not let in is waiting once
/// this returns.
let private enter (gate: Gate) =
    gate.Enter(CancellationToken.None, ignore) |> Async.StartImmediateAsTask

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``over the bound, a check waits for the running ones, the state is released, and it goes on`` () =
    task {
        let releases = ref 0

        let gate, heap, log =
            gateAt (10L * oneGb) (fun heap ->
                Interlocked.Increment &releases.contents |> ignore
                Volatile.Write(&heap.contents, 2L * oneGb))

        let! first = enter gate
        Volatile.Write(&heap.contents, 11L * oneGb)
        let second = enter gate
        let third = enter gate

        test <@ first && not second.IsCompleted && not third.IsCompleted @>
        let releasedWhileRunning = Volatile.Read &releases.contents
        test <@ releasedWhileRunning = 0 @>

        gate.Leave()
        let! admitted = Threading.Tasks.Task.WhenAll(second, third)

        test <@ admitted = [| true; true |] @>
        test <@ releases.Value = 1 && gate.Releases = 1 @>
        let lines = List.ofSeq log
        test <@ lines.Length = 2 @>
        test <@ lines[0].Contains "managed heap 11.00 GB is above 10.00 GB; pausing new checks while 1 finish" @>

        test
            <@
                lines[1].Contains
                    "managed heap 11.00 GB -> 2.00 GB; checks go on, next pause above 10.00 GB. Growth outside the GC is not covered"
            @>
    }

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a release that frees little raises the limit by a quarter, so checks do not pause again at once`` () =
    task {
        let gate, heap, _ = gateAt (10L * oneGb) ignore
        Volatile.Write(&heap.contents, 12L * oneGb)
        let! first = enter gate
        let! second = enter gate
        test <@ first && second && gate.Releases = 1 @>

        gate.Leave()
        gate.Leave()
        Volatile.Write(&heap.contents, 16L * oneGb)
        let! third = enter gate
        test <@ third && gate.Releases = 2 @>
    }

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``over the bound again after few checks, the gate raises the limit once and then releases`` () =
    task {
        let gate, heap, log =
            gateAt (10L * oneGb) (fun heap -> Volatile.Write(&heap.contents, oneGb))

        let checkAt (size: int64) =
            task {
                Volatile.Write(&heap.contents, size)
                let! entered = enter gate
                test <@ entered @>
                gate.Leave()
            }

        for _ in 1..10 do
            do! checkAt oneGb

        do! checkAt (11L * oneGb)
        test <@ gate.Releases = 1 @>

        // One check since, and a release after ten waits for five.
        do! checkAt (11L * oneGb)
        test <@ gate.Releases = 1 @>
        test <@ (Seq.last log).Contains "the next release waits until it passes 13.75 GB" @>
        do! checkAt (13L * oneGb)
        test <@ gate.Releases = 1 @>

        // Still under five checks, but the limit rises only once: the heap stays bounded.
        do! checkAt (14L * oneGb)
        test <@ gate.Releases = 2 @>
    }

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a check cancelled during a pause gives up, and the gate still reopens for the others`` () =
    task {
        let gate, heap, _ =
            gateAt (10L * oneGb) (fun heap -> Volatile.Write(&heap.contents, oneGb))

        let! _ = enter gate
        Volatile.Write(&heap.contents, 11L * oneGb)
        use cts = new CancellationTokenSource()
        // The one that finds the heap over the bound, so the pause is its doing.
        let cancelled = gate.Enter(cts.Token, ignore) |> Async.StartImmediateAsTask
        let waiting = enter gate
        cts.Cancel()
        let! gaveUp = cancelled
        test <@ not gaveUp @>

        gate.Leave()
        let! admitted = waiting
        test <@ admitted @>
    }

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a release that throws is logged and the checks go on`` () =
    task {
        let gate, heap, log = gateAt (10L * oneGb) (fun _ -> failwith "boom")
        Volatile.Write(&heap.contents, 11L * oneGb)
        let! admitted = enter gate
        test <@ admitted && gate.Releases = 0 @>
        test <@ log |> Seq.exists (fun line -> line.Contains "failed, checks go on: boom") @>
    }

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``the bound is three eighths of the memory up to 12 GB, unless the variable gives one`` () =
    let none (_: string) : string = null
    test <@ resolveBound none (32L * oneGb) = (12L * oneGb, None) @>
    test <@ resolveBound none (36L * oneGb) = (12L * oneGb, None) @>
    test <@ resolveBound none (16L * oneGb) = (6L * oneGb, None) @>
    test <@ resolveBound (fun _ -> " 1.5 ") (32L * oneGb) = (oneGb + oneGb / 2L, None) @>

    for bad in [ "lots"; "0"; "-3"; "NaN" ] do
        let bound, warning = resolveBound (fun _ -> bad) (32L * oneGb)
        test <@ bound = 12L * oneGb && warning.IsSome @>

/// One file of a generated test project: records, a union, closures over anonymous records
/// and async blocks, and a use of a file halfway up, so a check reaches some files above it,
/// as a test file reaches its helpers.
let private testSource (project: string) (index: int) =
    [ $"module %s{project}.F%d{index}"
      "open System"
      $"type Row = {{ Id: int; Name: string; At: DateTime option; Total: decimal; Tags: Map<string, int> }}"
      "type Choice = | A of Row | B of string * int | C of Choice list"
      for k in 0..19 do
          $"let f%d{k} (rows: Row list) (x: int) ="
          $"    rows |> List.filter (fun r -> r.Id > x && r.Name.Length > %d{k}) |> List.groupBy (fun r -> r.At)"
          "    |> List.map (fun (g, rs) -> {| Key = g; Total = rs |> List.sumBy (fun r -> r.Total); Label = $\"{g}-{x}\" |})"
          "    |> List.map (fun a -> async {"
          "        let! y = async { return a.Total * 2m }"
          "        return if x > 1 then sprintf \"%s %M\" a.Label y else a.Label })"
      if index = 0 then
          "let value = 1"
      else
          $"let value = %s{project}.F%d{index / 2}.value + 1" ]
    |> String.concat "\n"

/// Check every file of two generated test projects of `filesPerProject` files, four at a time, as a scan does, with
/// a memory gate at `bound` above the live heap before the scan, when there is one: the
/// live heap's largest growth, and how often the gate released the checker's state.
let private scanTwoTestProjects (filesPerProject: int) (bound: int64 option) : int64 * int =
    withTempDir "check-memory-scan" (fun dir ->
        let checker = Daemon.Daemon.createChecker ()
        let script = IO.Path.Combine(dir, "references.fsx")
        IO.File.WriteAllText(script, "")

        let framework, _ =
            scriptProjectOptions (checker, script, FSharp.Compiler.Text.SourceText.ofString "")
            |> Async.RunSynchronously

        let projects =
            [ for name in [ "UnitTests"; "DatabaseTests" ] do
                  let folder = IO.Path.Combine(dir, name)
                  IO.Directory.CreateDirectory folder |> ignore

                  let files =
                      [| for index in 0 .. filesPerProject - 1 do
                             let path = IO.Path.Combine(folder, $"F%d{index}.fs")
                             IO.File.WriteAllText(path, testSource name index)
                             path |]

                  { framework with
                      ProjectFileName = IO.Path.Combine(folder, $"%s{name}.fsproj")
                      SourceFiles = files
                      OtherOptions = framework.OtherOptions |> Array.filter (fun o -> not (o.EndsWith ".fsx")) } ]

        // The framework's imports are the checker's for good, whatever the gate releases, so
        // they are loaded before the baseline is read.
        let warm = projects.Head.SourceFiles[0]

        checker.ParseAndCheckFileInProject(
            warm,
            0,
            FSharp.Compiler.Text.SourceText.ofString (IO.File.ReadAllText warm),
            projects.Head
        )
        |> Async.RunSynchronously
        |> ignore

        let start = GC.GetTotalMemory true

        let memory =
            bound
            |> Option.map (fun bound -> start + bound, { processSeams with Log = printfn "%s" })

        let pipeline =
            CheckPipeline.CheckPipeline(checker, repoRoot = dir, ?memory = memory)

        for project in projects do
            pipeline.RegisterProject(project.ProjectFileName, project)

        let errors, growth =
            HeapPin.peakSurvivingHeapGrowth (fun () ->
                [ for project in projects do
                      for file in project.SourceFiles do
                          async {
                              match! pipeline.CheckFile(Events.AbsFilePath.create file) with
                              | Some { CheckResults = Events.FullCheck(_, results) } ->
                                  return
                                      results.Diagnostics
                                      |> Array.filter (fun d ->
                                          d.Severity = FSharp.Compiler.Diagnostics.FSharpDiagnosticSeverity.Error)
                                      |> Array.map (fun d -> d.ToString())
                                      |> List.ofArray
                              | other -> return [ $"%s{file}: no full check, got %A{other}" ]
                          } ]
                |> WorkScheduler.parallelWithin 4
                |> Async.RunSynchronously
                |> List.concat)

        test <@ List.isEmpty errors @>
        growth, pipeline.MemoryReleases)

[<Fact(Timeout = 120000)>]
let ``files checked after a release of the pipeline's checker check as before it`` () =
    // A bound under any heap, so the gate acts at the first file. `scanTwoTestProjects`
    // fails on any error in a file.
    let _, releases = scanTwoTestProjects 3 (Some(megabytes -1_000_000L))
    test <@ releases >= 1 @>

[<Literal>]
let private HeapPinFilter =
    "*a scan of two large test projects stays near its memory bound*"

/// The peak growth of one scan with a gate and of the same scan without one, which is the
/// code before FSHW-158.
type ScanPair =
    { GatedBytes: int64
      Releases: int
      UngatedBytes: int64 }

    /// A share and not a size: both peaks rise on a loaded machine.
    member this.Percent = this.GatedBytes * 100L / this.UngatedBytes

/// Pairs measured one after another, each in a process of its own, until one is under
/// `limit` percent or there are `most`. In one process a later pair would start on what the
/// earlier one left, and freeing that during a scan makes its growth read low. `None` in
/// the child process that measures a pair.
let rec private pairsUntilUnder (limit: int64) (most: int) (earlier: ScanPair list) : ScanPair list option =
    let pair =
        HeapPin.growthInOwnProcess HeapPinFilter (fun () ->
            let gated, releases = scanTwoTestProjects 50 (Some(megabytes 100L))
            let ungated, _ = scanTwoTestProjects 50 None

            { GatedBytes = gated
              Releases = releases
              UngatedBytes = ungated })

    match pair with
    | None -> None
    | Some pair ->
        let pairs = earlier @ [ pair ]

        if pair.Percent < limit || pairs.Length = most then
            Some pairs
        else
            pairsUntilUnder limit most pairs

/// The share that tells a bounded scan from an unbounded one. Bounded pairs read 44 to 53
/// percent, and up to 76 on a loaded machine. The unbounded peak hardly moves
/// with load: 280 to 284 MB in ten runs.
[<Literal>]
let private LimitPercent = 85L

/// Load blurs one pair, while without the bound every pair stays near 100, so one pair under
/// the limit is enough. A failure prints every pair.
[<Fact(Timeout = RepeatedHeapPinTestCapMs)>]
let ``a scan of two large test projects stays near its memory bound`` () =
    pairsUntilUnder LimitPercent 3 []
    |> Option.iter (fun pairs ->
        test <@ pairs |> List.exists (fun pair -> pair.Percent < LimitPercent) @>
        // Few releases: each makes the checks after it compute files again.
        test <@ pairs |> List.forall (fun pair -> pair.Releases >= 1 && pair.Releases <= 10) @>)
