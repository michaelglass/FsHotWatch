/// `fshw analyze`: the configured analyzers, and nothing else, over the tree on disk.
///
/// A one-shot in-process host with only the analyzers plugin registered: no build, no test
/// and no format pass, so it starts no test host and no daemon. The analyzer set, its
/// scopes, `failOnSeverity` and warnings-as-errors are the ones `check` uses, because the
/// same configuration registers the same plugin.
///
/// The answer is judged as `fshw findings` judges a daemon's (`Findings.answer`): every
/// file the project model compiles must hold a complete analysis of the bytes on disk, or
/// the run did not finish. A file that does not type-check gives the typed analyzers less
/// to look at, so an unsound check is a run that did not finish too.
module FsHotWatch.Cli.AnalyzeOnce

open System
open System.IO
open FsHotWatch
open FsHotWatch.ErrorLedger
open FsHotWatch.Cli.DaemonConfig

/// The exit code of a run that could not finish for a reason `Findings.Outcome` does not
/// name: nothing was verified, as `RunOnceBesideDaemon.RefusedExitCode` says it.
[<Literal>]
let UnfinishedExitCode = 2

/// `config` with the analyzers as its only plugin. The configured preprocessors stay: they
/// write sources the check analyzes. The formatter goes: it would rewrite the tree.
let analyzersOnly (config: DaemonConfiguration) : DaemonConfiguration =
    { stripConfig config with
        Format = FormatMode.Off
        Coverage = []
        Analyzers = config.Analyzers }

/// What the run came to.
type Conclusion =
    /// The analyzers saw a sound check of the tree; the answer says what they found.
    | Judged of Findings.Answer
    /// These files did not type-check, so the analyzers did not see all of the tree.
    | Unsound of errors: (string * ErrorEntry) list * answer: Findings.Answer

/// The conclusion from `answer` and the host's ledger, as `(source, entry)` per file.
let conclude (ledger: Map<string, (string * ErrorEntry) list>) (answer: Findings.Answer) : Conclusion =
    let unsound =
        ledger
        |> Map.toList
        |> List.collect (fun (file, entries) ->
            entries
            |> List.filter (fun (source, entry) ->
                source = PluginActivity.FcsInternalPluginName
                || source = PluginActivity.FcsPluginName
                   && entry.Severity = DiagnosticSeverity.Error)
            |> List.map (fun (_, entry) -> file, entry))

    match unsound with
    | [] -> Judged answer
    | errors -> Unsound(errors, answer)

let exitCode (conclusion: Conclusion) : int =
    match conclusion with
    | Judged answer -> Findings.Outcome.exitCode answer.Outcome
    | Unsound _ -> UnfinishedExitCode

/// The conclusion for a person, one line each.
let render (repoRoot: string) (conclusion: Conclusion) : string list =
    match conclusion with
    | Judged answer -> Findings.render "analyze" repoRoot answer
    | Unsound(errors, answer) ->
        [ yield
              $"analyze: could not finish — %d{errors.Length} type-check error(s), so the analyzers did not see all of the tree"
          for error in errors do
              yield Findings.findingLine repoRoot error
          if not answer.Findings.IsEmpty then
              yield $"analyze: %d{answer.Findings.Length} finding(s) so far"

              for finding in answer.Findings do
                  yield Findings.findingLine repoRoot finding ]

/// Read `daemon`'s settled analyzers in-process, as `fshw findings` reads a daemon's.
let private read (daemon: Daemon.Daemon) (repoRoot: string) (exclude: string list) (warningsAreFailures: bool) =
    let command = Analyzers.AnalyzerFindings.CommandName

    let seams: Findings.Seams =
        { IsRunning = fun () -> true
          WaitForRest = fun _ -> "rest"
          ReadReply =
            fun () ->
                match daemon.Host.RunCommandReply(command, [||]) |> Async.RunSynchronously with
                | Some(schema, json) -> Ipc.declaredOutputReply command schema json
                | None -> Ipc.unknownCommandReply command
          TreeHash = fun () -> TreeHash.compute repoRoot exclude
          Disk = fun reply -> Analyzers.AnalyzerFindings.diskView reply.ScopeRoot
          Now = HostClock.awakeUtc
          Sleep = ignore }

    // The host watches nothing, so waiting would change no answer.
    Findings.answer
        seams
        { Wait = false
          Timeout = TimeSpan.Zero
          WarningsAreFailures = warningsAreFailures }

/// Run the analyzers over `repoRoot` in `createDaemon`'s one-shot host and print what they
/// found to stdout. Exit 0 clean, 1 with findings, anything else when it could not finish.
let run
    (createDaemon: string -> Daemon.Daemon)
    (warningsAreFailures: bool)
    (repoRoot: string)
    (config: DaemonConfiguration)
    : int =
    let unfinished (why: string) =
        eprintfn $"fshw analyze: could not finish: %s{why}"
        UnfinishedExitCode

    match config.Analyzers with
    | None -> unfinished "no analyzers are configured in .fshw.json"
    | Some _ ->
        try
            let daemon = createDaemon repoRoot
            registerRunOncePlugins daemon repoRoot (analyzersOnly config)
            ScanHeartbeat.runOnceWithProgress daemon |> ignore

            match daemon.WaitForDiscoveryFailure().GetAwaiter().GetResult() with
            | Some message -> unfinished message
            | None ->
                // As `check` does before it grades: a suspect check is asked about once more.
                daemon.RecheckSuspectOnce daemon.Settle |> Async.RunSynchronously |> ignore
                daemon.Host.PruneVanishedErrors File.Exists |> ignore

                let conclusion =
                    read daemon repoRoot config.Exclude warningsAreFailures
                    |> conclude (daemon.Host.GetErrors())

                for line in render repoRoot conclusion do
                    printfn "%s" line

                exitCode conclusion
        with
        | ConfigErrorException message -> unfinished message
        | ex when IpcOutput.isVerdictWaitTimeout ex -> unfinished ex.Message
