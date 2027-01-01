/// The CLI side of the repository host: whether a worktree uses it, how the host is
/// launched, and how a CLI attaches its worktree.
///
/// Opt-in. A worktree uses the host when its `.fshw.json` says `"repositoryHost":
/// true`, or when `FSHW_REPOSITORY_HOST=1` says so for this shell (`0` turns it off).
/// Everything else keeps its own per-worktree daemon, which stays the default and the
/// fallback.
///
/// One host process serves every attached worktree of the repository. A crash or an
/// out-of-memory in that process ends every attached session at once, where separate
/// daemons would have lost only one; each worktree then reattaches (or starts its own
/// daemon) on its next command.
module FsHotWatch.Cli.RepositoryHostMode

open System
open System.IO
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading
open FsHotWatch
open FsHotWatch.AttachHandshake
open FsHotWatch.RepositoryIdentity
open FsHotWatch.SessionScope

/// Overrides the worktree's `repositoryHost` key for this shell: `1` on, `0` off.
[<Literal>]
let EnvVar = "FSHW_REPOSITORY_HOST"

/// `0` in a host's environment checks every worktree at its own paths instead of under
/// the repository's virtual root.
[<Literal>]
let VirtualRootEnvVar = "FSHW_VIRTUAL_ROOT"

/// `0` in a host's environment reads every in-repository reference where it is instead
/// of from the repository's import store.
[<Literal>]
let ImportStoreEnvVar = "FSHW_IMPORT_STORE"

/// True when `.fshw.json`'s text sets `"repositoryHost": true`.
let configured (configText: string) : bool =
    try
        let doc =
            JsonDocument.Parse(
                if String.IsNullOrWhiteSpace configText then
                    "{}"
                else
                    configText
            )

        try
            match doc.RootElement.TryGetProperty "repositoryHost" with
            | true, v -> v.ValueKind = JsonValueKind.True
            | _ -> false
        finally
            doc.Dispose()
    with _ ->
        false

/// Whether this worktree uses the repository host.
let enabled (configText: string) (getEnv: string -> string) : bool =
    match getEnv EnvVar with
    | null
    | "" -> configured configText
    | value -> value.Trim() = "1" || value.Trim().ToLowerInvariant() = "true"

/// True when `line` is an SDK version as `dotnet --version` prints one: three numeric
/// parts, then an optional prerelease suffix (`10.0.404`, `11.0.100-preview.1.26104.118`).
let private isSdkVersion (line: string) : bool =
    let core, suffix =
        match line.IndexOf '-' with
        | -1 -> line, ""
        | at -> line.Substring(0, at), line.Substring(at + 1)

    let numeric (part: string) =
        part.Length > 0 && part |> Seq.forall Char.IsAsciiDigit

    let suffixOk =
        suffix
        |> Seq.forall (fun c -> Char.IsAsciiLetterOrDigit c || c = '.' || c = '-')

    // A length test, not an `[| major; minor; patch |]` pattern: the compiler guards an array
    // pattern with a null test `Split` can never fail, a branch no input reaches (FSHW-38).
    let parts = core.Split '.'
    parts.Length = 3 && parts |> Array.forall numeric && suffixOk

/// The version in a `dotnet --version` capture. The capture holds stdout and stderr
/// together, and a `dotnet` reached through a wrapper (the factory's heavy-run shim, FSHW-23)
/// adds lines of its own around the SDK's, on either stream; those lines change from run to
/// run, so taken whole they made two probes of one SDK disagree. The one line that is a
/// version is the answer.
// slop: allow line scan over CLI output: `dotnet --version`'s contract is one version line,
// and ProcessHelper's capture cannot separate the wrapper's stderr from it.
let internal versionIn (output: string) : Result<string, string> =
    let lines =
        output.Split('\n', StringSplitOptions.TrimEntries ||| StringSplitOptions.RemoveEmptyEntries)

    // A list, not an array: the compiler guards an array pattern with a null test that
    // `Array.distinct` can never fail, a branch no input reaches (FSHW-38).
    match lines |> Array.filter isSdkVersion |> Array.distinct |> List.ofArray with
    | [ version ] -> Ok version
    | [] -> Error $"named no version: %s{String.Join(Environment.NewLine, lines)}"
    | several -> Error $"named more than one version: %s{String.Join(Environment.NewLine, several)}"

/// The .NET SDK `root` selects under `env`: `dotnet --version` run there, as that
/// worktree's shell would run it, given at most `bound`. Anything but a clean answer is
/// reported as such, and never matches a real version.
let sdkVersionWithin (bound: TimeSpan) (root: string) (env: SessionEnvironment) : string =
    isolated (fun () ->
        use _ = SessionEnvironment.install env
        // Reaped with this probe, whoever asks: the host itself has no session scope.
        let registry = ProcessRegistry.Registry()
        use _ = ProcessRegistry.install registry

        try
            match ProcessHelper.runProcess "dotnet" "--version" root [] (ProcessHelper.ProcessBounds.silent bound) with
            | ProcessHelper.Succeeded output ->
                match versionIn (ProcessHelper.ProcessOutput.text output) with
                | Ok version -> version
                | Error why -> $"unresolved (`dotnet --version` %s{why})"
            | ProcessHelper.Failed(code, _) -> $"unresolved (`dotnet --version` exited %d{code})"
            | _ -> "unresolved (`dotnet --version` did not complete)"
        with ex ->
            $"unresolved (`dotnet --version` could not run: %s{ex.Message})")

/// `sdkVersionWithin` 30 seconds.
let sdkVersion (root: string) (env: SessionEnvironment) : string =
    sdkVersionWithin (TimeSpan.FromSeconds 30.0) root env

/// The repository host could not be used: it did not start, or stopped answering.
type Unavailable =
    {
        Reason: HostLifecycle.FallbackReason
        /// For the user, naming the host's log.
        Message: string
        /// The repository's control paths: where its pid file and event log are.
        Control: RepositoryControlPaths
        /// The worktree's canonical root.
        Root: string
    }

/// The lines `status --repository` prints about the projects each worktree checks at its
/// own paths, from its `ListSessions` answer's `ownPaths`: nothing for a worktree with none,
/// or from a host that does not send them.
let ownPathsLines (node: JsonNode) : string list =
    match node["ownPaths"] with
    | null -> []
    | ownPaths ->
        // `List.collect`/`List.map`, not a `[ for … in … ]` comprehension: the compiler wraps
        // each comprehension loop's enumerator in a `finally` that tests `:? IDisposable`,
        // and the not-disposable jump can never be taken (`IEnumerator<T>` always is), so
        // it would stand as an uncovered branch no test can reach.
        ownPaths.AsObject()
        |> List.ofSeq
        |> List.collect (fun (KeyValue(root, entries)) ->
            let atOwnPaths =
                entries.AsArray() |> Seq.choose SessionFrames.AtOwnPaths.ofJson |> List.ofSeq

            if atOwnPaths.IsEmpty then
                []
            else
                $"  %s{root} checks %d{atOwnPaths.Length} project(s) at its own paths:"
                :: (atOwnPaths
                    |> List.map (fun (project, reason) ->
                        $"    %s{project}: %s{SessionFrames.AtOwnPaths.describe reason}")))

/// What attaching a worktree came to.
[<RequireQualifiedAccess>]
type Attach =
    /// The host serves this worktree as `session`, on `endpoint`.
    | Serving of endpoint: string * session: SessionId
    /// The host cannot serve this worktree; its own daemon should. Why, for the user.
    | OwnDaemon of reason: string
    /// The host is not there to ask, or stopped answering: its own daemon should serve
    /// the worktree, and the fallback is recorded (`recordFallback`).
    | Unavailable of Unavailable
    /// Stop: the host refused in a way no fallback may paper over.
    | Refused of message: string

/// Where the launch shell writes the pid of the host it backgrounded (`hostShellCommand`).
/// The host's own pid file (`RepositoryControlPaths.PidFile`) comes only once it has taken
/// the repository's lock.
let launchedPidFile (control: RepositoryControlPaths) : string =
    Path.Combine(control.Directory, "host.launched.pid")

/// Whether a host is still on its way up: the one this repository's last launch started, or
/// the one the host's own pid file names. The second because, of two hosts launched at once,
/// the one that loses the repository's lock exits while the winner is still starting.
let hostStarting (control: RepositoryControlPaths) : bool =
    [ launchedPidFile control; control.PidFile ]
    |> List.exists (PidFile.tryRead >> Option.exists RepositoryHost.processAlive)

/// `attach`, with the endpoint's liveness probe and the attach exchange (endpoint,
/// request JSON → response JSON) supplied.
let internal attachWith
    (probe: string -> bool)
    (exchange: string -> string -> Async<Result<string, RepositoryIpc.ExchangeError>>)
    (stateHome: string)
    (launch: RepositoryControlPaths -> unit -> bool)
    (startupBound: TimeSpan)
    (repoRoot: string)
    (configText: string)
    : Attach =
    match resolveWorktree repoRoot with
    | Error e -> Attach.Refused $"this checkout has no repository identity: %s{IdentityError.describe e}"
    | Ok worktree ->
        let control = repositoryControlPaths stateHome worktree.Repository

        let up () = probe control.Endpoint

        /// Up, launching the host first when nothing answers.
        let upOrLaunched () =
            if up () then
                Ok()
            else
                let starting = launch control

                // `startupBound` of awake time (AUTOMATION-1488).
                let stillStarting =
                    HostClock.pollWhile HostClock.awakeUtc (fun () -> Thread.Sleep 100) startupBound (fun () ->
                        not (up ()) && starting ())

                // Asked last: a host can come up between the two questions.
                if up () then
                    Ok()
                elif stillStarting then
                    Error $"did not start within %.0f{startupBound.TotalSeconds}s"
                else
                    Error "exited before it served"

        /// The host is not there to ask, or stopped answering: this worktree's own daemon
        /// serves it, unless the host still holds this worktree's session, and with it the
        /// lock that daemon would take.
        let unavailable (reason: HostLifecycle.FallbackReason) (message: string) =
            match RepositoryHost.HostSessionRecord.tryReadLive RepositoryHost.processAlive worktree.Root.Value with
            | Some held ->
                Attach.Refused
                    $"%s{message}; it still holds this worktree's session (pid %d{held.HostPid}), so this \
                      worktree's own daemon cannot take the worktree until that process exits: stop it \
                      (`kill %d{held.HostPid}`) and run the command again"
            | None ->
                Attach.Unavailable
                    { Reason = reason
                      Message = message
                      Control = control
                      Root = worktree.Root.Value }

        match upOrLaunched () with
        | Error why ->
            unavailable
                HostLifecycle.FallbackReason.HostDidNotStart
                $"the repository host %s{why}; see %s{control.HostLog}"
        | Ok() ->
            let request =
                { requestFor
                      (ProtocolIdentity.current ())
                      worktree
                      IncarnationExpectation.Fresh
                      (ConfigDigest.ofText configText) with
                    Environment = SessionEnvironment.variables (SessionEnvironment.ofProcess repoRoot) }

            // No reply, or no connection, after the probe answered: the host exited in
            // between (its idle grace ran out), or hung up mid-frame. Not a failure of
            // this attach — relaunch if it is gone, and ask once more.
            let exchangeOnce () =
                exchange control.Endpoint (encodeRequest request) |> Async.RunSynchronously

            let answered =
                match exchangeOnce () with
                | Error _ when (upOrLaunched ()).IsOk -> exchangeOnce ()
                | first -> first

            match answered |> Result.map decodeResponse with
            | Ok(Ok(AttachedReply(session, _, _))) -> Attach.Serving(control.Endpoint, session)
            | Ok(Ok(RefusedReply(kind, message, _))) when AttachRefusal.fallsBackToOwnDaemon kind ->
                Attach.OwnDaemon message
            | Ok(Ok(RefusedReply(_, message, _))) -> Attach.Refused message
            | Ok(Error e) -> Attach.Refused $"the repository host's reply could not be read: %A{e}"
            | Error e ->
                unavailable
                    HostLifecycle.FallbackReason.HostStoppedAnswering
                    $"the repository host stopped answering during attach (%s{RepositoryIpc.ExchangeError.describe e}); see %s{control.HostLog}"

/// Record in the repository's event log that this client fell back to its worktree's own
/// daemon at `at`, naming the host the repository's pid file names, if it names one.
/// False when the record cannot be written.
let recordFallback (at: DateTime) (unavailable: Unavailable) : bool =
    let hostPid =
        // MGA-ERROR-REPORT-001:ok — no pid file, or an unreadable one, names no host.
        try
            match Int32.TryParse(File.ReadAllText(unavailable.Control.PidFile).Trim()) with
            | true, pid -> Some pid
            | _ -> None
        with _ ->
            None

    HostLifecycle.recordFallback
        (HostLifecycle.eventLogPath unavailable.Control)
        at
        Environment.ProcessId
        { Reason = unavailable.Reason
          Detail = unavailable.Message
          Root = unavailable.Root
          HostPid = hostPid }

/// Attach `repoRoot`, launching the host (`launch`) when nothing serves the
/// repository's endpoint yet. `launch` answers how to ask whether the host is still
/// starting: it is waited for while it is, and at most `startupBound`. `stateHome`
/// is where repository hosts keep their control state (`FsHwPaths.stateHome`).
let attach (stateHome: string) (launch: RepositoryControlPaths -> unit -> bool) (startupBound: TimeSpan) =
    attachWith RepositoryIpc.isRunning RepositoryIpc.attach stateHome launch startupBound

/// The shell line that backgrounds the repository host for the worktree at `root`,
/// appending its output to the host log and leaving its pid in `pidFile`.
let hostShellCommand (exe: string) (toolPrefix: string) (root: string) (logFile: string) (pidFile: string) : string =
    let q = DetachedLaunch.shellQuote

    $"nohup %s{q exe} %s{toolPrefix}host %s{q root} >> %s{q logFile} 2>&1 < /dev/null & echo $! > %s{q pidFile}"

/// The settings a host launched from the worktree at `launchRoot` runs with.
let hostSettings
    (launchRoot: ResolvedWorktree)
    (sinkFor: ResolvedWorktree -> Logging.LogSink)
    (watchConfig: ResolvedWorktree -> (unit -> unit) -> IDisposable)
    (sessionResources: ResolvedWorktree -> IDisposable list)
    (describe: unit -> JsonObject)
    : RepositoryHost.HostSettings =
    let environment = SessionEnvironment.ofProcess launchRoot.Root.Value

    { Identity =
        { Protocol = ProtocolIdentity.current ()
          Repository = launchRoot.Repository }
      Control = repositoryControlPaths (FsHwPaths.stateHome ()) launchRoot.Repository
      Environment = environment
      Toolchain = sdkVersion launchRoot.Root.Value environment
      ToolchainOf = fun worktree env -> sdkVersion worktree.Root.Value env
      SinkFor = sinkFor
      WatchConfig = watchConfig
      SessionResources = sessionResources
      Describe = describe }

/// The lines `status --repository` prints about the host itself, from its
/// `ListSessions` answer: its footprint, its lifecycle counts, and whether the host
/// before it exited without recording a stop. A field the host did not send prints
/// nothing.
let hostHealthLines (node: JsonNode) : string list =
    let int64Of (n: JsonNode) (name: string) = n[name].GetValue<int64>()
    let mb (n: JsonNode) (name: string) = int64Of n name / 1048576L

    [ match node["footprint"] with
      | null -> ()
      | f ->
          let workingSet = mb f "workingSetBytes"
          let managed = mb f "managedBytes"
          let committed = mb f "gcCommittedBytes"
          yield $"  footprint: working set %d{workingSet} MB, managed %d{managed} MB, GC committed %d{committed} MB"
      match node["lifecycle"] with
      | null -> ()
      | l ->
          let refused =
              l["refused"].AsObject()
              |> Seq.map (fun kv -> kv.Key, kv.Value.GetValue<int64>())
              |> List.ofSeq

          let refusedTotal = refused |> List.sumBy snd

          let byKind =
              match refused with
              | [] -> ""
              | kinds ->
                  let listed = kinds |> List.map (fun (k, n) -> $"%s{k} %d{n}") |> String.concat ", "
                  $" (%s{listed})"

          let ended = l["ended"]
          let stopped = int64Of ended "stopped"
          let faulted = int64Of ended "faulted"

          let attached = int64Of l "attached"
          let rejoined = int64Of l "rejoined"
          let reloaded = int64Of l "reloaded"
          let undelivered = int64Of l "undelivered"

          yield
              $"  lifecycle: %d{attached} attached, %d{rejoined} rejoined, %d{reloaded} reloaded, %d{refusedTotal} refused%s{byKind}, %d{stopped + faulted} ended (%d{faulted} faulted), %d{undelivered} undelivered"

          if l["previousHostUnclean"].GetValue<bool>() then
              let who =
                  match l["previousHostPid"] with
                  | null -> ""
                  | pid -> $" (pid %d{pid.GetValue<int>()})"

              let log = l["eventLog"].GetValue<string>()
              yield $"  the previous host%s{who} exited without recording a stop; events: %s{log}" ]
