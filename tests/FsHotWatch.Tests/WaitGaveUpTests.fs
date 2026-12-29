/// FSHW-222: a check whose wait on the daemon gave up says which wait and at what limit, in its
/// verdict and in the agent envelope. It used to say only that the check "ended without
/// publishing a verdict", and the wait's own words went to `.fshw/agent-output.log` alone.
///
/// Serialized with the other process-global mutators: the check prints to the console.
[<Xunit.Collection(FsHotWatch.Tests.TestHelpers.LogGlobalCollectionName)>]
module FsHotWatch.Tests.WaitGaveUpTests

open System
open System.Threading.Tasks
open Xunit
open Swensen.Unquote
open FsHotWatch.Cli
open FsHotWatch.Cli.IpcOutput
open FsHotWatch.Ipc
open FsHotWatch.Tests.TestHelpers

/// The fault a client gets when the daemon's scan wait gives up with `message`, over a real pipe.
let private scanWaitFault (message: string) : exn =
    let givingUp (config: DaemonRpcConfig) =
        { config with
            WaitForScanGeneration = fun _ -> Task.FromException<unit>(WaitGaveUpException message) }

    match RpcCancellationTests.callServed givingUp (fun pipe -> IpcClient.waitForScan pipe 0L) with
    | Choice2Of2 fault, _ -> fault
    | Choice1Of2 reply, _ -> failwith $"expected the wait to give up, but it replied: %s{reply}"

/// A check whose scan wait and verdict wait end as given: its exit code, the reasons its
/// envelope gives, and the reason in its verdict.
let private checkEnding (waitForScan: unit -> string) (waitForComplete: unit -> string) =
    withTempDir "wait-gave-up" (fun root ->
        let exitCode =
            pollAndRender
                ProgressRenderer.Agent
                CheckVerdict.InnerLoop
                root
                []
                (fun _ -> [])
                false
                waitForScan
                waitForComplete
                (fun () -> "{}")
                (fun () -> failwith "a check whose wait gave up reads no diagnostics")
                (fun () -> BaselineFixtures.reportOf (IpcParsing.FullSuite(1, None)))
                (fun _ -> IpcParsing.ReachUnavailable "this drive offers no projection")
                ignore

        let report, _ = Verdict.reportWithCoverage root []

        let reasons =
            AgentEnvelope.factsOf (AgentEnvelope.Evidence.AfterRun report) exitCode
            |> Option.map _.Reasons

        let recorded =
            match Verdict.read root with
            | Verdict.Reading.Found verdict ->
                match verdict.Outcome with
                | Verdict.Incomplete reason -> reason
                | other -> failwith $"expected an incomplete verdict, got %A{other}"
            | other -> failwith $"expected a verdict, got %A{other}"

        exitCode, reasons, recorded)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a check whose scan wait gave up names that wait and its limit in its verdict and envelope`` () =
    let message = "WaitForScan made no progress for its 3630s deadline"
    let fault = scanWaitFault message

    let ending =
        checkEnding (fun () -> raise fault) (fun () -> failwith "the scan wait gave up first")

    test <@ ending = (2, Some [ message ], message) @>

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a check whose verdict wait gave up names that wait and its limit in its verdict and envelope`` () =
    let message =
        "WaitForComplete timed out after 01:00:00 without progress; still running: test-prune (1h 0m)"

    let ending =
        checkEnding (fun () -> "idle") (fun () -> raise (TimeoutException message))

    test <@ ending = (2, Some [ message ], message) @>
