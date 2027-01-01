/// What woven code reads beside its own source, recorded and then changed: a test whose trace
/// saw the old state is selected (AUTOMATION-1573).
module TestPrune.Trace.Tests.ChangedInputTests

open System
open System.IO
open Xunit
open Swensen.Unquote
open TestPrune.Trace
open TestPrune.Trace.Model
open TestPrune.Trace.Recorder
open TestPrune.Trace.TraceStore

[<Literal>]
let private Variable = "FX_VARIABLE"

/// The repository the recorded run saw: `probed` is a directory, `absent` is not there.
let private writeRecordedState (root: string) =
    File.WriteAllText(Path.Combine(root, "copied.txt"), "one")
    Directory.CreateDirectory(Path.Combine(root, "probed")) |> ignore

/// One woven FxDriver run over a repository of its own: the inputs each scope recorded, and
/// the root they were recorded under.
let private recordedRun =
    lazy
        (let root = (FsHotWatch.TestRoots.TestRoot.freshDirectory "tp-changed").FullName

         for file in [ "global.json"; "FsHotWatch.slnx" ] do
             File.Copy(FsHotWatch.TestRoots.RepositoryTree.path file, Path.Combine(root, file))

         writeRecordedState root
         let dir, woven = WeaverTests.weaveFx [ Redirects.pass () ]

         try
             let out = Path.Combine(dir, "traces")

             let code, output =
                 Launch.run
                     (Path.Combine(dir, "FxDriver"))
                     []
                     [ Contract.OutEnv, out
                       Contract.IdsEnv, string woven.Manifest.IdCount
                       Contract.RepoRootEnv, root
                       "FX_CHANGING_INPUTS", root
                       Variable, "one" ]
                     dir
                     (TimeSpan.FromMinutes 1.0)

             if code <> 0 then
                 failwith $"FxDriver exited %d{code}: %s{output}"

             let dumps, _ = DumpReader.readDirectory out
             root, dumps |> List.collect (fun d -> d.Scopes)
         finally
             WeaverTests.deleteScratch dir)

let private hashNow (root: string) (environment: Map<string, string>) (input: string * string) =
    TraceIngest.currentInputHash root environment input

/// The rules that select the test that ran driver scope `scope`, when its trace was stored
/// over the recorded state and `change` was made since.
let private selectedAfter (scope: string) (environment: Map<string, string>) (change: string -> unit) =
    let recordedRoot, scopes = recordedRun.Value
    // A repository of this case's own, in the recorded state.
    let root = (FsHotWatch.TestRoots.TestRoot.freshDirectory "tp-changed-now").FullName

    writeRecordedState root

    let inputs =
        scopes
        |> List.filter (fun s -> s.Key = "T:" + scope)
        |> List.collect _.Inputs
        |> List.choose (fun i -> TraceIngest.inputOf recordedRoot (Map [ Variable, "one" ]) i)
        |> List.map (fun (kind, key, _) -> kind, key, (hashNow root (Map [ Variable, "one" ]) (kind, key)).Value)
        |> Array.ofList

    let traces: StoredTraces =
        { Tests =
            Map
                [ "P|C|t",
                  { Complete = true
                    Reasons = []
                    OwnScopes = [ 1L ]
                    StaticInitScopes = [] } ]
          Scopes = readOnlyDict [ 1L, ({ Symbols = [||]; Inputs = inputs }: StoredScope) ] }

    let select environment =
        (TraceSelect.select "P" [ "P|C|t" ] traces (fun _ -> None) (hashNow root environment)).Selected

    // Nothing changed yet: the trace still holds.
    test <@ select (Map [ Variable, "one" ]) = Map.empty @>
    change root
    select environment |> Map.tryFind "P|C|t" |> Option.defaultValue []

let private unchangedEnvironment = Map [ Variable, "one" ]

let private probedBecomesAFile (root: string) =
    Directory.Delete(Path.Combine(root, "probed"))
    File.WriteAllText(Path.Combine(root, "probed"), "")

[<Fact(Timeout = 180000)>]
let ``a test that saw no file because a directory was there is selected when the directory becomes a file`` () =
    test <@ not (selectedAfter "fileExists" unchangedEnvironment probedBecomesAFile).IsEmpty @>

[<Fact(Timeout = 180000)>]
let ``a test that saw a directory is selected when it becomes a file`` () =
    test <@ not (selectedAfter "directoryExists" unchangedEnvironment probedBecomesAFile).IsEmpty @>

[<Fact(Timeout = 180000)>]
let ``a test that asked Path.Exists is selected when the path appears`` () =
    test
        <@
            not
                (selectedAfter "pathExists" unchangedEnvironment (fun root ->
                    File.WriteAllText(Path.Combine(root, "absent"), "")))
                    .IsEmpty
        @>

[<Theory(Timeout = 180000)>]
[<InlineData("fileCopy")>]
[<InlineData("copyTo")>]
let ``a test that read a file by copying it is selected when the file changes`` (scope: string) =
    test
        <@
            not
                (selectedAfter scope unchangedEnvironment (fun root ->
                    File.WriteAllText(Path.Combine(root, "copied.txt"), "two")))
                    .IsEmpty
        @>

[<Fact(Timeout = 180000)>]
let ``a test that read an environment variable is selected when the variable changes`` () =
    test <@ not (selectedAfter "variable" (Map [ Variable, "two" ]) ignore).IsEmpty @>

[<Fact(Timeout = 180000)>]
let ``a test that read an environment variable is selected when the variable is unset`` () =
    test <@ not (selectedAfter "variable" Map.empty ignore).IsEmpty @>

/// Whether the temporary directory's disk ignores case, asked of the disk.
let private respelled (path: string) =
    let other =
        String.map
            (fun c ->
                if Char.IsUpper c then
                    Char.ToLowerInvariant c
                else
                    Char.ToUpperInvariant c)
            path

    other, Directory.Exists other

[<Fact>]
let ``a path whose case differs from the root's is inside it exactly when the disk ignores case`` () =
    let root = (FsHotWatch.TestRoots.TestRoot.freshDirectory "tp-case").FullName
    let other, ignoresCase = respelled root
    let state = RecorderState(8, None, null)
    state.RepoRoot <- root
    state.EnterScope "T:case"
    Io.NoteWith(state, "read", Path.Combine(other, "a.json"))

    let noted =
        state.CurrentScope().Inputs.Keys
        |> Seq.map (fun (struct (kind, path)) -> kind, path)
        |> List.ofSeq

    // Spelled with the root's own case, which is how ingestion finds it under the root.
    let expected =
        if ignoresCase then
            [ "read", Path.Combine(root, "a.json") ]
        else
            []

    test <@ noted = expected @>

[<Fact>]
let ``a path that differs from the root in case is inside it only when the disk finds the root so`` () =
    let under (ignoresCase: bool) (full: string) =
        Io.UnderRoot(full, "/Repo/", (fun path -> ignoresCase && path = "/rEPO"))

    test <@ under true "/repo/src/A.fs" = "/Repo/src/A.fs" @>
    test <@ under true "/REPO" = "/Repo" @>
    test <@ isNull (under false "/repo/src/A.fs") @>
    test <@ isNull (under true "/repo-sibling/A.fs") @>
    test <@ under false "/Repo/src/A.fs" = "/Repo/src/A.fs" @>

[<Fact(Timeout = 180000)>]
let ``a woven read of the whole environment is recorded as one`` () =
    let _, scopes = recordedRun.Value
    let read = scopes |> List.find (fun s -> s.Key = "T:wholeEnvironment")
    test <@ read.Inputs |> List.map _.Kind = [ WholeEnvironment ] @>

[<Fact>]
let ``a variable's hash follows its value, an empty value differs from none, and case does not hide a change`` () =
    let hash (variables: (string * string) list) =
        Fingerprint.hashVariable (Map variables) "Name"

    test <@ hash [] = "unset" && hash [ "Other", "x" ] = "unset" @>
    test <@ hash [ "Name", "" ] <> "unset" @>
    test <@ hash [ "Name", "a" ] <> hash [ "Name", "b" ] @>
    test <@ hash [ "NAME", "a" ] <> hash [ "NAME", "b" ] @>
