/// Ingestion: turns one traced run of one test project (its process dumps, its CTRF
/// outcomes and its weave manifest) into stored per-test traces.
///
/// Dumps from every process of the run are merged by scope key; a traced child process
/// records into the scope that started it. Probe ids are joined to symbols at their
/// current version hash, file inputs are hashed as they are now, and each test links the
/// fixture, collection and pool scopes it inherited. A trace is complete only when its
/// test passed, every executed source file still matches the PDB it was built from, every
/// executed id mapped, and every child process it started recorded too. Otherwise the
/// reasons are stored with it: nothing is silently partial.
module TestPrune.Trace.TraceIngest

open System
open System.IO
open System.Security.Cryptography
open System.Text
open System.Text.Json
open TestPrune.Trace.Model
open TestPrune.Trace.Joiner
open TestPrune.Trace.TraceStore

/// One traced run of one test project, ready to ingest.
type IngestRequest =
    {
        RunId: string
        TestProject: string
        /// Root the joiner resolves PDB documents against.
        RepoRoot: string
        /// Root the recorder filtered file inputs against; input keys are relative to it.
        /// The same directory in production; a test fixture may index a sub-tree.
        InputRoot: string
        Kind: RunKind
        /// The input tree hash when the run was launched.
        LaunchTreeHash: string
        /// The input tree hash now; a difference means the index no longer describes the binary.
        CurrentTreeHash: string
        /// The directory the run's processes dumped into.
        DumpDir: string
        Shadow: ShadowBin.Shadow
        /// The environment the host launched the run with (`TraceSession.TraceLaunch.HostEnvironment`).
        HostEnvironment: Map<string, string>
        /// The project's CTRF outcomes.
        Outcomes: TestOutcome list
        Symbols: TestPrune.Ports.SymbolStore
        /// Repo-relative files folded into the environment fingerprint.
        FingerprintFiles: string list
        /// Environment variables folded into the environment fingerprint.
        FingerprintEnv: string list
        RecordedAt: DateTimeOffset
    }

/// A step of an ingestion that stores traces, in the order they run.
type IngestStep =
    /// Reading the dumps and joining them to symbols, inputs and tests.
    | JoinStep
    /// Reading the tests' previous traces and finding the order-unstable symbols.
    | PreviousTracesStep
    | RecordStep
    | CollectGarbageStep
    | SymbolFactsStep

/// An ingestion step as the log names it.
let ingestStepName =
    function
    | JoinStep -> "join"
    | PreviousTracesStep -> "previous traces"
    | RecordStep -> "record"
    | CollectGarbageStep -> "collect garbage"
    | SymbolFactsStep -> "facts"

/// What an ingestion did, for the host's log line and status.
type IngestSummary =
    {
        /// How the run was stored.
        Status: RunStatus
        /// Why the run stored no traces; empty when it did.
        Reason: string
        /// None when no trace was stored.
        EnvFingerprint: string option
        /// Distinct CTRF names that ran (every outcome except Skipped).
        Executed: int
        /// Executed names matched to a recorded test scope.
        Traced: int
        /// Stored traces with no incomplete reason.
        Complete: int
        /// Executed names with no recorded test scope, in CTRF order.
        UntracedExecuted: string list
        /// Tests per incomplete-reason kind (the reason code before any ':').
        ReasonCounts: Map<string, int>
        /// Summed over every usable dump.
        Counters: HitCounters
        /// (dump file, why) for every dump that was not used.
        RejectedDumps: (string * string) list
        CpuMs: int64
        /// Distinct executed probe ids that mapped to neither a symbol nor a file.
        UnmappedIds: int
        /// Symbols this ingestion found order-unstable (`unstableSymbols`).
        UnstableSymbols: int
        /// How long each step took, in the order they ran; empty when no trace was stored.
        Steps: (IngestStep * TimeSpan) list
    }

/// The `stats_json` of a recorded run. Field names are the serialized names; the type is
/// public because System.Text.Json serializes a non-public F# record as `{}`.
type RunStats =
    { executed: int
      traced: int
      complete: int
      unmappedIds: int
      cpuMs: int64
      counters: HitCounters
      rejected: string[] }

/// The scope unattributed hits record into. Stored with the run, never linked to a test.
[<Literal>]
let AmbientScope = "A:ambient"

/// The stored key of a test: "<project>|<class>|<method>".
let testKey (project: string) (cls: string) (meth: string) = $"%s{project}|%s{cls}|%s{meth}"

/// The '/'-separated path of `absPath` relative to `repoRoot`, or None when it is not under
/// it. A shadow-bin path (`bin/Traced/`) is keyed as the build output it mirrors (`bin/Debug/`).
let repoRelative (repoRoot: string) (absPath: string) : string option =
    let prefix =
        Path.TrimEndingDirectorySeparator(Path.GetFullPath repoRoot)
        + string Path.DirectorySeparatorChar

    let full = Path.GetFullPath absPath

    if full.StartsWith(prefix, StringComparison.Ordinal) then
        let rel = full.Substring(prefix.Length).Replace('\\', '/')
        Some(("/" + rel).Replace("/bin/Traced/", "/bin/Debug/").Substring 1)
    else
        None

/// The refusal stored when a project's weave set is empty. Nothing was probed, so every
/// test would otherwise look traced with an empty, "verified" trace.
let nothingWovenReason (repoRoot: string) : string =
    "no-woven-assembly: the weave set is empty, so no probe could fire. No assembly in the build output has a "
    + $"portable PDB naming a source document under %s{repoRoot}. PDB paths mapped to /_/ by "
    + "ContinuousIntegrationBuild, DeterministicSourcePaths or a PathMap cause this: build the traced run without them."

let private hex (b: byte[]) =
    Convert.ToHexString(b).ToLowerInvariant()

let private sha256Text (s: string) =
    hex (SHA256.HashData(Encoding.UTF8.GetBytes s))

/// The version hash of every indexed symbol: its ContentHash when it has one occurrence,
/// else the hash of its sorted (file|hash) pairs (a `.fsi` and its `.fs`). Phase 2 must
/// compute "current version" with this same function.
let versionHashes (store: TestPrune.Ports.SymbolStore) : Map<string, string> =
    store.GetAllSymbols()
    |> List.groupBy (fun s -> s.FullName)
    |> List.map (fun (name, occ) ->
        // tryExactlyOne rather than a `[ one ]` list pattern: groupBy never yields an
        // empty group, and SDK 10.0.4xx compiles the list pattern to an emptiness check
        // whose empty arm cannot be reached.
        match List.tryExactlyOne occ with
        | Some one -> name, one.ContentHash
        | None ->
            name,
            occ
            |> List.map (fun o -> o.SourceFile + "|" + o.ContentHash)
            |> List.sort
            |> String.concat "\n"
            |> sha256Text)
    |> Map.ofList

let private zero =
    { Test = 0L
      Class = 0L
      Collection = 0L
      Assembly = 0L
      Override = 0L
      StaticInit = 0L
      Ambient = 0L
      Overflow = 0L }

let private add (a: HitCounters) (b: HitCounters) =
    { Test = a.Test + b.Test
      Class = a.Class + b.Class
      Collection = a.Collection + b.Collection
      Assembly = a.Assembly + b.Assembly
      Override = a.Override + b.Override
      StaticInit = a.StaticInit + b.StaticInit
      Ambient = a.Ambient + b.Ambient
      Overflow = a.Overflow + b.Overflow }

let private norm (s: string) = s.Replace('+', '.')

/// A CTRF name up to its argument list, nested classes dotted.
let private stemOf (name: string) =
    let n = norm name

    match n.IndexOf '(' with
    | -1 -> n
    | i -> n.Substring(0, i)

let private severity =
    function
    | Failed -> 3
    | OtherOutcome -> 2
    | Skipped -> 1
    | Passed -> 0

/// What one probe id contributes to the scope that hit it.
type private Effect =
    | Entry of name: string * hash: string
    | FileLevel of repoRelativePath: string * hash: string
    | Reason of IncompleteReason

/// A dump whose ids belong to another weave would join against the wrong manifest.
let private validate (idCount: int) (d: ProcessDump) : Result<ProcessDump, string> =
    if d.IdCount <> idCount then
        Error $"id count %d{d.IdCount}, manifest %d{idCount}"
    else
        match
            d.Scopes
            |> List.tryPick (fun s -> s.Ids |> Array.tryFind (fun id -> uint32 id >= uint32 idCount))
        with
        | Some id -> Error $"probe id %d{id} outside the manifest's %d{idCount}"
        | None -> Ok d

/// The effects of every probe id: its joined symbol or file-level entry, plus the reason
/// its source document makes it incomplete.
let private effectsOf (req: IngestRequest) (versions: Map<string, string>) : Effect list[] * bool[] * string list =
    let manifest = req.Shadow.Manifest
    let targets = joinManifest (ofStore req.Symbols req.RepoRoot) manifest

    let docState =
        manifest.Documents
        |> Map.map (fun doc recorded ->
            repoRelative req.RepoRoot doc
            |> Option.bind (fun rel ->
                match Fingerprint.hashFile req.RepoRoot rel with
                | "missing" -> Some(NotIndexed rel)
                | now when recorded <> "" && now <> recorded -> Some(SourceDrift rel)
                | _ -> None))

    let fileHashes =
        targets
        |> Seq.choose (function
            | ToFile rel -> Some rel
            | _ -> None)
        |> Seq.distinct
        |> Seq.map (fun rel -> rel, Fingerprint.hashFile req.RepoRoot rel)
        |> Map.ofSeq

    let effects =
        Seq.init manifest.IdCount (fun id -> [ Reason(UnmappedCode $"#%d{id} (no-row)") ])
        |> Array.ofSeq

    let unmapped = Array.create manifest.IdCount true

    for row in manifest.Rows do
        let detail why =
            UnmappedCode $"%s{row.TypeName}::%s{row.Member} (%s{why})"

        let joined, isUnmapped =
            match targets.[row.Id] with
            | ToSymbol n ->
                match versions.TryFind n with
                | Some h -> [ Entry(n, h) ], false
                | None -> [ Reason(detail "no-version") ], true
            | ToFile rel -> [ FileLevel(rel, fileHashes.[rel]) ], false
            | Dropped -> [], false
            | Unmapped why -> [ Reason(detail why) ], true

        let drift =
            row.Document
            |> Option.bind (fun d -> docState.TryFind d |> Option.flatten)
            |> Option.map Reason
            |> Option.toList

        effects.[row.Id] <- drift @ joined
        unmapped.[row.Id] <- isUnmapped

    let probed =
        targets
        |> Seq.choose (function
            | ToSymbol n -> Some n
            | _ -> None)
        |> Seq.distinct
        |> List.ofSeq

    effects, unmapped, probed

/// The hash of the entries `list` finds in a directory (paths relative to it,
/// '/'-separated, sorted), or "absent" when it does not exist.
let private listingHash (list: string -> string list) (dir: string) =
    if Directory.Exists dir then
        list dir
        |> Seq.map (fun e -> Path.GetRelativePath(dir, e).Replace('\\', '/'))
        |> Seq.sort
        |> String.concat "\n"
        |> sha256Text
    else
        "absent"

/// The hash of a directory's own entries.
let private ownEntriesHash: string -> string =
    listingHash (Directory.GetFileSystemEntries >> List.ofArray)

/// The hash of a directory's whole tree, as `SafeWalk` walks it: a directory it does not
/// enter (`.git`, `node_modules`, `bin`, `obj`, a symlinked one) counts as an entry, and
/// what lies under that directory does not. `TraceSelect` claims no file there either.
let private treeHash: string -> string =
    listingHash TestPrune.SafeWalk.enumerateEntries

/// A path's permissions as `metaHash` hashes them: the read-only and hidden attributes when
/// `isWindows`, else the Unix file mode. The attributes read works on every OS, so both
/// sources are testable anywhere; the mode read is Unix-only.
let permissionsOf (isWindows: bool) (path: string) : string =
    if isWindows then
        string (int (File.GetAttributes path &&& (FileAttributes.ReadOnly ||| FileAttributes.Hidden)))
    else
        string (int (File.GetUnixFileMode path))

/// The current hash of a path's metadata: its content (a file's bytes, a directory's own
/// entries as `list` hashes them) and its permissions (the Unix file mode, or the read-only
/// and hidden attributes on Windows), or "absent". Times are left out on purpose: a
/// checkout does not preserve them, so hashing them would invalidate every trace in every
/// fresh clone. A content edit therefore also invalidates a test that read only a time or
/// a length, which over-approximates soundly.
let metaHash (path: string) : string =
    let permissions () =
        permissionsOf (OperatingSystem.IsWindows()) path

    if File.Exists path then
        sha256Text (hex (SHA256.HashData(File.ReadAllBytes path)) + "|" + permissions ())
    elif Directory.Exists path then
        sha256Text (ownEntriesHash path + "|" + permissions ())
    else
        "absent"

/// SHA-256 of the sorted type-definition full names (nested with `+`) of an open PE file.
let private typeNamesHash (pe: System.Reflection.PortableExecutable.PEReader) : string =
    let md = System.Reflection.Metadata.PEReaderExtensions.GetMetadataReader pe

    let rec fullName (h: System.Reflection.Metadata.TypeDefinitionHandle) =
        let t = md.GetTypeDefinition h
        let name = md.GetString t.Name
        let outer = t.GetDeclaringType()

        if outer.IsNil then
            match md.GetString t.Namespace with
            | "" -> name
            | ns -> ns + "." + name
        else
            fullName outer + "+" + name

    md.TypeDefinitions
    |> Seq.map fullName
    |> Seq.sort
    |> String.concat "\n"
    |> sha256Text

/// SHA-256 of an assembly's type-definition full names (nested with `+`), sorted: what a
/// whole-assembly type sweep sees. Read from metadata, so the assembly is never loaded;
/// "absent" when the file is missing or is not an assembly.
let typeSetHash (path: string) : string =
    if not (File.Exists path) then
        "absent"
    else
        try
            // Disposed explicitly: `use` compiles a null check no reader here can take.
            let pe = new System.Reflection.PortableExecutable.PEReader(File.OpenRead path)

            try
                typeNamesHash pe
            finally
                pe.Dispose()
        // Not a PE file, a PE file with no metadata, or one that could not be read: no type set,
        // which differs from any recorded one, so the test is reselected.
        with _ ->
            "absent"


/// The current hash of a stored input, by its stored kind code and key (a repo-relative path,
/// or a variable's name in `environment`, which is what the tests are launched with), or None
/// for a kind this reader does not know. The one definition of an input's current hash:
/// ingestion (`inputOf`) and selection both compute it here.
let currentInputHash (root: string) (environment: Map<string, string>) (kind: string, rel: string) : string option =
    let p = Path.Combine(root, rel)

    match kind with
    | "read" -> Some(Fingerprint.hashFile root rel)
    // What is there, not only that something is: a caller of `Scopes.NoteInput` may have asked
    // for a file or for a directory.
    | "exists" ->
        Some(
            if File.Exists p then "file"
            elif Directory.Exists p then "directory"
            else "absent"
        )
    | "exists-file" -> Some(if File.Exists p then "present" else "absent")
    | "exists-dir" -> Some(if Directory.Exists p then "present" else "absent")
    | Recorder.Contract.EnvironmentVariableKind -> Some(Fingerprint.hashVariable environment rel)
    | "list" -> Some(ownEntriesHash p)
    // Every entry of the tree `treeHash` walks, whatever pattern the listing used: one
    // added or removed at any depth changes the hash.
    | "list-deep" -> Some(treeHash p)
    | "meta" -> Some(metaHash p)
    | "types" -> Some(typeSetHash p)
    | _ -> None

/// The (kind, key, hash) of a recorded input as it is now, or None when it is a path outside
/// the input root or of a kind that cannot be compared (`incomparableInputs`).
let inputOf (root: string) (environment: Map<string, string>) (i: RecordedInput) =
    let file =
        match i.Kind with
        | FileRead -> Some "read"
        | ExistenceProbe -> Some "exists"
        | FileExistenceProbe -> Some "exists-file"
        | DirectoryExistenceProbe -> Some "exists-dir"
        | DirectoryListing -> Some "list"
        | DeepDirectoryListing -> Some "list-deep"
        | MetadataRead -> Some "meta"
        | TypeSet -> Some "types"
        // Joined to the type's symbol by ingestion (`reflectedSymbols`), not hashed.
        | TypeReflected
        | EnvironmentVariable
        | WholeEnvironment
        | UnknownInputKind _ -> None

    let stored =
        match i.Kind, file with
        | EnvironmentVariable, _ -> Some(Recorder.Contract.EnvironmentVariableKind, i.Path)
        | _, Some kind -> repoRelative root i.Path |> Option.map (fun rel -> kind, rel)
        | _, None -> None

    stored
    |> Option.bind (fun (kind, key) ->
        currentInputHash root environment (kind, key)
        |> Option.map (fun hash -> kind, key, hash))

/// An input of a kind this reader does not know, or a read of the whole environment, cannot be
/// compared on replay, so its scope is incomplete.
let private incomparableInputs (inputs: RecordedInput list) =
    inputs
    |> List.choose (fun i ->
        match i.Kind with
        | UnknownInputKind kind -> Some(UnknownInput kind)
        | WholeEnvironment -> Some WholeEnvironmentRead
        | _ -> None)

/// The symbols a scope's union reflection names (`type` inputs), at their current versions:
/// a type of a repository assembly (one of `repoAssemblies`, the weave set's assembly names)
/// whose CLR name the index knows (`typeCandidates`). A repository type the index does not
/// know is `UnmappedCode "reflected-type:<name>"`, which makes the trace incomplete. A type of
/// any other assembly (FSharp.Core's `option`, a package's union), wherever its file is, is
/// not the repository's code: no edit here changes it.
let reflectedSymbols
    (ix: SymbolIndex)
    (versions: Map<string, string>)
    (repoAssemblies: Set<string>)
    (inputs: RecordedInput list)
    : (string * string) list * IncompleteReason list =
    let resolved =
        inputs
        |> List.choose (fun i ->
            match i.Kind with
            | TypeReflected ->
                match i.Path.LastIndexOf '|' with
                | -1 -> None
                | cut ->
                    let file = i.Path.Substring(0, cut)
                    let name = i.Path.Substring(cut + 1)

                    if not (repoAssemblies.Contains(Path.GetFileNameWithoutExtension file)) then
                        None
                    else
                        match typeCandidates name |> List.tryFind ix.Exists with
                        | Some symbol ->
                            match versions.TryFind symbol with
                            | Some h -> Some(Ok(symbol, h))
                            | None -> Some(Error(UnmappedCode $"reflected-type:%s{name}"))
                        | None -> Some(Error(UnmappedCode $"reflected-type:%s{name}"))
            | _ -> None)
        |> List.distinct

    (resolved
     |> List.choose (function
         | Ok s -> Some s
         | Error _ -> None)),
    (resolved
     |> List.choose (function
         | Error r -> Some r
         | Ok _ -> None))

/// The number of each distinct value, in the order they were first seen.
type private Numbering<'k when 'k: equality>() =
    let numbers = Collections.Generic.Dictionary<'k, int>()
    let values = ResizeArray<'k>()

    member _.Of(value: 'k) : int =
        match numbers.TryGetValue value with
        | true, n -> n
        | _ ->
            let n = values.Count
            numbers.[value] <- n
            values.Add value
            n

    member _.Value(n: int) : 'k = values.[n]
    member _.Count = values.Count

/// The numbers in exactly one of two unions of number sets.
let private differing (count: int) (left: int array seq) (right: int array seq) : int list =
    let unionOf (sets: int array seq) =
        let bits = Collections.BitArray count

        // `Seq.iter` rather than `for`, here and below: `for` over a sequence compiles a null
        // check on the enumerator that no test can take.
        sets |> Seq.iter (Array.iter (fun n -> bits.[n] <- true))

        bits

    let difference = (unionOf left).Xor(unionOf right)

    if difference.HasAnySet() then
        List.init count id |> List.filter (fun n -> difference.[n])
    else
        []

/// Symbols that appeared in or vanished from a test's trace although nothing the test ran
/// or read changed: every symbol of the old trace still has the version it was recorded at,
/// the inputs are identical, and both traces are complete. A deterministic test runs the
/// same code then, so a difference is order or memoisation (a factory only the first test
/// to force it records). Those symbols are a fallback class for selection (R6).
///
/// `previous` holds the tests' traces before this run, `contents` the content of this run's
/// scopes, `traces` this run's tests. Each scope's content is gone through once, whatever
/// number of tests share it; a test then only unions numbers.
let unstableSymbols
    (currentVersions: Map<string, string>)
    (previous: StoredTraces)
    (contents: Map<string, ScopeContent>)
    (traces: TestTrace list)
    : Set<string> =
    let names = Numbering<string>()
    let inputs = Numbering<string * string * string>()

    let numbered (symbols: (string * string) seq) (read: (string * string * string) seq) =
        symbols |> Seq.map (fst >> names.Of) |> Array.ofSeq, read |> Seq.map inputs.Of |> Array.ofSeq

    let oldScopes = Collections.Generic.Dictionary<int64, int array * int array>()
    let changedScopes = Collections.Generic.HashSet<int64>()

    previous.Scopes
    |> Seq.iter (fun (KeyValue(id, scope)) ->
        oldScopes.[id] <- numbered scope.Symbols scope.Inputs

        if
            scope.Symbols
            |> Array.exists (fun (n, h) -> currentVersions.TryFind n <> Some h)
        then
            changedScopes.Add id |> ignore)

    let newScopes =
        contents |> Map.map (fun _ content -> numbered content.Symbols content.Inputs)

    traces
    |> Seq.collect (fun t ->
        match previous.Tests.TryFind t.TestKey with
        | Some old when old.Complete && t.Reasons.IsEmpty ->
            let oldIds = old.OwnScopes @ old.StaticInitScopes

            if oldIds |> List.exists changedScopes.Contains then
                []
            else
                let before = oldIds |> List.map (fun id -> oldScopes.[id])
                let now = t.ScopeKeys |> List.map (fun key -> newScopes.[key])

                match differing inputs.Count (List.map snd before) (List.map snd now) with
                | [] -> differing names.Count (List.map fst before) (List.map fst now)
                | _ -> []
        | _ -> [])
    |> Seq.distinct
    |> Seq.map names.Value
    |> Set.ofSeq

let private summaryOf status reason (executed: string list) counters rejected cpu =
    { Status = status
      Reason = reason
      EnvFingerprint = None
      Executed = executed.Length
      Traced = 0
      Complete = 0
      UntracedExecuted = executed
      ReasonCounts = Map.empty
      Counters = counters
      RejectedDumps = rejected
      CpuMs = cpu
      UnmappedIds = 0
      UnstableSymbols = 0
      Steps = [] }

/// Ingest one traced run of one test project into `store`. A run with an empty weave set
/// is stored `refused`; a run with no usable main-process dump is stored `failed` with no
/// tests (those keep any older trace). Otherwise every recorded test gets a trace, complete
/// or with its reasons, and a full run drops the traces of tests it did not trace.
///
/// Once `ct` is cancelled nothing more of the run is stored: this raises
/// `OperationCanceledException`, unless the traces were already being written, which then
/// finishes. The traces name the files the tests read as they are now, so a host that lets
/// its caller edit them again cancels first.
let ingestWith (ct: Threading.CancellationToken) (store: Store) (req: IngestRequest) : IngestSummary =
    ct.ThrowIfCancellationRequested()
    let clock = Diagnostics.Stopwatch.StartNew()
    let manifest = req.Shadow.Manifest

    let results =
        DumpReader.readEach req.DumpDir
        |> List.map (fun (f, r) -> f, r |> Result.bind (validate manifest.IdCount))

    // A process no test started that ran no test itself, next to one that ran the tests, is
    // not part of the run: a test-host controller (MTP runs one under `--coverage`) is the
    // same woven app and records its startup, but the test host it launched ran the tests.
    // With no such test host, every dump is kept, so a run whose filter selected nothing
    // still has its main-process dump.
    let dumps =
        let valid = results |> List.choose (snd >> Result.toOption)

        let ranTests (d: ProcessDump) =
            d.Scopes |> List.exists (fun sc -> sc.Test.IsSome)

        if valid |> List.exists (fun d -> d.ParentScope.IsNone && ranTests d) then
            valid |> List.filter (fun d -> d.ParentScope.IsSome || ranTests d)
        else
            valid

    let rejected =
        results
        |> List.choose (fun (f, r) ->
            match r with
            | Error why -> Some(f, why)
            | Ok _ -> None)

    let counters = dumps |> List.fold (fun acc d -> add acc d.Counters) zero
    let cpu = dumps |> List.sumBy (fun d -> d.CpuMs)

    let executed =
        req.Outcomes
        |> List.filter (fun o -> o.Outcome <> Skipped)
        |> List.map (fun o -> o.Name)
        |> List.distinct

    let run fingerprint status reason statsJson : TraceRun =
        { RunId = req.RunId
          TestProject = req.TestProject
          TreeHash = req.LaunchTreeHash
          EnvFingerprint = fingerprint
          RecordedAt = req.RecordedAt
          Kind = req.Kind
          Status = status
          Reason = reason
          StatsJson = statsJson }

    let rejectedText =
        rejected |> List.map (fun (f, why) -> $"%s{Path.GetFileName f}: %s{why}")

    let mainDump = dumps |> List.tryFind (fun d -> d.ParentScope.IsNone)

    if manifest.Rows.Length = 0 then
        let why = nothingWovenReason req.RepoRoot
        store.RecordRunWithoutTraces(run "" Refused why "{}")
        summaryOf Refused why executed counters rejected cpu
    elif mainDump.IsNone then
        let why =
            if rejectedText.IsEmpty then
                "recorder-no-output"
            else
                "recorder-no-output; rejected: " + String.concat "; " rejectedText

        store.RecordRunWithoutTraces(run "" FailedToRecord why "{}")
        summaryOf FailedToRecord why executed counters rejected cpu
    else
        let gathered =
            Fingerprint.gather
                req.RepoRoot
                req.FingerprintFiles
                req.FingerprintEnv
                mainDump.Value
                req.Shadow.OriginalDepsJsonSha256
                req.Shadow.WeaveTests

        let fp = Fingerprint.compute gathered
        // What the fingerprint is made of, so a prediction miss can name what differed.
        store.RecordFingerprintInputs(fp, Fingerprint.toJson gathered)

        let versions = versionHashes req.Symbols
        let effects, unmappedId, probed = effectsOf req versions
        let merged = RunScopes.merged dumps

        let tracedChildren =
            dumps
            |> List.choose (fun d -> d.ParentScope |> Option.map (fun p -> p, d.Pid))
            |> Set.ofList

        let index = ofStore req.Symbols req.RepoRoot

        let repoAssemblies = req.Shadow.Manifest.Rows |> Seq.map _.Assembly |> Set.ofSeq

        let contentOf (m: RecordedScope) : ScopeContent * IncompleteReason list =
            let hits = m.Ids |> List.ofArray |> List.collect (fun id -> effects.[id])
            let reflected, unreflected = reflectedSymbols index versions repoAssemblies m.Inputs

            let children =
                m.Children
                |> List.filter (fun c ->
                    not (tracedChildren.Contains(m.Key, c.Pid) || ChildNote.isTrusted req.RepoRoot c))
                |> List.map (ChildNote.name >> ChildProcessUntraced)
                |> List.append (incomparableInputs m.Inputs)

            { Key = m.Key
              Symbols =
                (hits
                 |> List.choose (function
                     | Entry(n, h) -> Some(n, h)
                     | _ -> None))
                @ reflected
              Inputs =
                (hits
                 |> List.choose (function
                     | FileLevel(rel, h) -> Some("file-level", rel, h)
                     | _ -> None))
                @ (m.Inputs |> List.choose (inputOf req.InputRoot req.HostEnvironment)) },
            (hits
             |> List.choose (function
                 | Reason r -> Some r
                 | _ -> None))
            @ children
            @ unreflected
            |> List.distinct

        let contents = merged |> Map.map (fun _ m -> contentOf m)

        let runOnly (key: string) =
            key = AmbientScope || RunScopes.isStaticInit key

        // Fixture, collection and pool scopes a test inherits: the recorded scopes reachable
        // through parents and links. Ambient and static-init scopes are never reached this way.
        let rec closure (seen: Set<string>) (keys: string list) =
            match keys with
            | [] -> seen
            | k :: rest when seen.Contains k || runOnly k || not (merged.ContainsKey k) -> closure seen rest
            | k :: rest -> closure (seen.Add k) (merged.[k].Parents @ merged.[k].Links @ rest)

        // Static-init scopes of the types the test (and what it inherits) touched.
        let statics = RunScopes.staticInheritance manifest merged

        let exact = req.Outcomes |> List.groupBy (fun o -> o.Name) |> Map.ofList
        let byStem = req.Outcomes |> List.groupBy (fun o -> stemOf o.Name) |> Map.ofList

        // CTRF rows of a test scope: its display name, else its class and method.
        let rowsOf (t: TestIdentity) =
            exact.TryFind t.Display
            |> Option.orElse (byStem.TryFind(norm (t.Class + "." + t.Method)))
            |> Option.defaultValue []

        let testScopes =
            merged
            |> Map.toList
            |> List.choose (fun (_, m) -> m.Test |> Option.map (fun t -> t, m))

        let processWide =
            [ if counters.Overflow > 0L then
                  RecorderOverflow
              yield! rejectedText |> List.map DumpRejected
              if req.LaunchTreeHash <> req.CurrentTreeHash then
                  TreeMoved ]

        let tests =
            testScopes
            |> List.groupBy (fun (t, _) -> testKey req.TestProject t.Class t.Method)
            |> List.map (fun (key, scopes) ->
                let rows = scopes |> List.collect (fst >> rowsOf) |> List.distinct

                let status =
                    rows
                    |> List.map (fun o -> o.Outcome)
                    |> List.sortByDescending severity
                    |> List.tryHead

                let linked =
                    let held = closure Set.empty (scopes |> List.map (fun (_, m) -> m.Key))
                    Set.union held (statics held) |> Set.toList

                let reasons =
                    [ match status with
                      | None -> NoOutcome
                      | Some Passed -> ()
                      | Some s -> NotPassed s
                      yield! linked |> List.collect (fun k -> snd contents.[k])
                      yield! processWide ]
                    |> List.distinct

                ({ TestKey = key
                   Status = status
                   Reasons = reasons
                   ScopeKeys = linked }
                : TestTrace),
                rows |> List.map (fun o -> o.Name))

        let tracedNames = tests |> List.collect snd |> Set.ofList
        let traces = tests |> List.map fst
        let linkedScopes = traces |> List.collect (fun t -> t.ScopeKeys) |> Set.ofList

        let scopes =
            contents
            |> Map.toList
            |> List.filter (fun (k, _) -> linkedScopes.Contains k || runOnly k)
            |> List.map (snd >> fst)

        let unmappedIds =
            merged
            |> Map.toSeq
            |> Seq.collect (fun (_, m) -> m.Ids)
            |> Seq.distinct
            |> Seq.filter (fun id -> unmappedId.[id])
            |> Seq.length

        let complete = traces |> List.filter (fun t -> t.Reasons.IsEmpty) |> List.length
        let traced = executed |> List.filter tracedNames.Contains

        let stats: RunStats =
            { executed = executed.Length
              traced = traced.Length
              complete = complete
              unmappedIds = unmappedIds
              cpuMs = cpu
              counters = counters
              rejected = Array.ofList rejectedText }

        let status =
            if req.LaunchTreeHash <> req.CurrentTreeHash then
                TreeMovedDuringRun
            else
                Recorded

        // Symbols run only by type initializers no test of this run inherited: no trace
        // names them, so a change to one is verified by nothing but the static walk.
        let staticInitOnly =
            contents
            |> Map.toList
            |> List.filter (fun (k, _) -> RunScopes.isStaticInit k && not (linkedScopes.Contains k))
            |> List.collect (fun (_, (content, _)) -> content.Symbols |> List.map fst)
            |> List.distinct

        let joined = clock.Elapsed

        let timed (work: unit -> 'a) : 'a * TimeSpan =
            let before = clock.Elapsed
            let result = work ()
            result, clock.Elapsed - before

        // Each test's previous trace is read before this run replaces it.
        let unstable, previousTraces =
            timed (fun () ->
                let previous = store.ReadByScope(traces |> List.map _.TestKey, fp)
                unstableSymbols versions previous (contents |> Map.map (fun _ (content, _) -> content)) traces)

        ct.ThrowIfCancellationRequested()

        let (), recorded =
            timed (fun () -> store.RecordRun(run fp status "" (JsonSerializer.Serialize stats), scopes, traces))

        let (), collected =
            timed (fun () ->
                store.CollectGarbage(
                    req.TestProject,
                    fp,
                    (match req.Kind with
                     | FullRun -> Some(traces |> List.map (fun t -> t.TestKey) |> Set.ofList)
                     | PartialRun -> None)
                ))

        let (), facts =
            timed (fun () ->
                store.RecordSymbolFacts(req.TestProject, fp, ProbedFact, probed)
                store.RecordSymbolFacts(req.TestProject, fp, StaticInitFact, staticInitOnly)
                store.RecordSymbolFacts(req.TestProject, fp, UnstableFact, Set.toList unstable))

        { Status = status
          Reason = ""
          EnvFingerprint = Some fp
          Executed = executed.Length
          Traced = traced.Length
          Complete = complete
          UntracedExecuted = executed |> List.filter (tracedNames.Contains >> not)
          ReasonCounts =
            traces
            |> List.collect (fun t -> t.Reasons |> List.map (fun r -> (reasonCode r).Split(':').[0]) |> List.distinct)
            |> List.countBy id
            |> Map.ofList
          Counters = counters
          RejectedDumps = rejected
          CpuMs = cpu
          UnmappedIds = unmappedIds
          UnstableSymbols = unstable.Count
          Steps =
            [ JoinStep, joined
              PreviousTracesStep, previousTraces
              RecordStep, recorded
              CollectGarbageStep, collected
              SymbolFactsStep, facts ] }

/// `ingestWith`, never cancelled.
let ingest (store: Store) (req: IngestRequest) : IngestSummary =
    ingestWith Threading.CancellationToken.None store req
