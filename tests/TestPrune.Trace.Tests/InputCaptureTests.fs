/// File-read and child-process capture. The shim tests swap the process-wide recorder, so
/// they run in the non-parallel counters collection.
[<Xunit.Collection("recorder-counters")>]
module TestPrune.Trace.Tests.InputCaptureTests

open System
open System.Diagnostics
open System.IO
open System.Reflection
open System.Text
open System.Threading
open System.Xml.Linq
open Xunit
open Swensen.Unquote
open Mono.Cecil
open Mono.Cecil.Cil
open TestPrune.Trace
open TestPrune.Trace.Model
open TestPrune.Trace.Recorder
open TestPrune.Trace.Tests

let private shimType name =
    typeof<Probes>.Assembly.GetType(name, true)

let private bclType (name: string) =
    [ "System.Private.CoreLib"
      "System.Diagnostics.Process"
      "System.Private.Xml"
      "System.Private.Xml.Linq"
      "FSharp.Core" ]
    |> List.pick (fun a -> Type.GetType(name + ", " + a, false) |> Option.ofObj)

/// The runtime type Cecil spells `name`; a generic instance such as
/// `IEnumerable`1<System.String>` is written `IEnumerable`1[System.String]` by reflection.
let private reflectionType (name: string) =
    bclType (name.Replace('<', '[').Replace('>', ']'))

let private shimFor (r: Redirects.Redirect) =
    let ps = r.Params |> List.map reflectionType |> Array.ofList

    let shimParams =
        if r.IsInstance then
            Array.append [| bclType r.DeclaringType |] ps
        else
            ps

    (shimType r.ShimType).GetMethod(r.Shim, BindingFlags.Public ||| BindingFlags.Static, null, shimParams, null)

let private recorderWithRoot (root: string) =
    let state = RecorderState(8, None, null)
    state.RepoRoot <- root
    state

let private inputsOf (scope: Scope) =
    scope.Inputs.Keys |> Seq.map (fun (struct (k, p)) -> k, p) |> Set.ofSeq

let private withRecorder (state: RecorderState) (f: unit -> unit) =
    let saved = Runtime.state
    Runtime.state <- state

    try
        f ()
    finally
        Runtime.state <- saved

[<Fact>]
let ``every redirect names a shim with the original's stack shape`` () =
    for r in Redirects.table do
        let bcl = bclType r.DeclaringType
        let ps = r.Params |> List.map reflectionType |> Array.ofList
        let shim = shimFor r
        test <@ not (isNull shim) @>

        let expectedReturn =
            if r.Name = ".ctor" then
                bcl
            else
                let flags =
                    (if r.IsInstance then
                         BindingFlags.Instance
                     else
                         BindingFlags.Static)
                    ||| BindingFlags.Public

                bcl.GetMethod(r.Name, flags, null, ps, null).ReturnType

        test <@ shim.ReturnType = expectedReturn @>

[<Fact>]
let ``reads under the repository are noted on the current scope; reads outside are not`` () =
    let state = recorderWithRoot Fixtures.repoRoot
    state.EnterScope "T:t"
    let inside = Path.Combine(Fixtures.repoRoot, "global.json")
    Io.NoteWith(state, "read", inside)
    Io.NoteWith(state, "read", "/etc/hosts")
    // A sibling whose name merely starts with the root's name is outside it.
    Io.NoteWith(state, "read", Fixtures.repoRoot + "-sibling/x.json")
    Io.NoteWith(state, "read", null)
    Io.NoteWith(state, "read", "bad\000path")
    Io.NoteWith(state, "list", Fixtures.repoRoot)
    test <@ inputsOf (state.CurrentScope()) = set [ "read", inside; "list", Fixtures.repoRoot ] @>

[<Fact>]
let ``nothing is noted without a recorder or a repository root`` () =
    Io.NoteWith(null, "read", "/x")
    let state = RecorderState(8, None, null)
    Io.NoteWith(state, "read", Path.Combine(Fixtures.repoRoot, "global.json"))
    test <@ state.Scopes |> Seq.forall (fun s -> s.Inputs.IsEmpty) @>

[<Fact>]
let ``a repository root with a trailing separator still matches`` () =
    let state =
        recorderWithRoot (Fixtures.repoRoot + string Path.DirectorySeparatorChar)

    state.EnterScope "T:t"
    let inside = Path.Combine(Fixtures.repoRoot, "global.json")
    Io.NoteWith(state, "read", inside)
    test <@ inputsOf (state.CurrentScope()) = set [ "read", inside ] @>

[<Fact>]
let ``inputs go to static init, then the current scope, then ambient`` () =
    let state = recorderWithRoot Fixtures.repoRoot
    let file = Path.Combine(Fixtures.repoRoot, "global.json")
    Io.NoteWith(state, "read", file)
    state.EnterStatic "N.T"
    Io.NoteWith(state, "exists", file)
    state.ExitStatic()

    let byKey key =
        state.Scopes |> Seq.find (fun s -> s.Key = key)

    test <@ inputsOf (byKey "A:ambient") = set [ "read", file ] @>
    test <@ inputsOf (byKey "S:N.T") = set [ "exists", file ] @>

[<Fact>]
let ``every file shim notes its input and does what the original does`` () =
    // The recorder's root is a miniature repository this test alone owns (AUTOMATION-1775):
    // the shims below LIST it recursively and compare two listings, which on the real
    // repository raced every build and test writing there between the two.
    use repository = FsHotWatch.TestRoots.TestRoot.create "trace-io"
    let root = repository.Path

    for relative in [ "global.json"; "FsHotWatch.slnx" ] do
        File.Copy(FsHotWatch.TestRoots.RepositoryTree.path relative, repository.Under relative)

    for relative in [ "src/a.json"; "scripts/b.json"; "tests/c.txt" ] do
        Directory.CreateDirectory(Path.GetDirectoryName(repository.Under relative))
        |> ignore

        File.WriteAllText(repository.Under relative, "{}")

    // A private copy under the root: some shims open with FileShare.None, which fails while
    // any other process reads the root's own global.json.
    let inputDir = repository.Under "input"

    let file = Path.Combine(inputDir, "global.json")
    Directory.CreateDirectory inputDir |> ignore
    File.Copy(Path.Combine(root, "global.json"), file)
    let text = File.ReadAllText file
    let solution = Path.Combine(root, "FsHotWatch.slnx")
    let size = FileInfo(file).Length
    let state = recorderWithRoot root
    state.EnterScope "T:io"
    let ct = CancellationToken.None

    let scratch = repository.Under "scratch"

    Directory.CreateDirectory scratch |> ignore
    let written = Path.Combine(scratch, "w.txt")
    let copied = Path.Combine(scratch, "copied.txt")

    // Another reader of the root's global.json while this runs, as a build or daemon read the
    // repository's when this test failed with "being used by another process" in a full-suite run.
    use _concurrentReader =
        new FileStream(Path.Combine(root, "global.json"), FileMode.Open, FileAccess.Read, FileShare.Read)

    try
        withRecorder state (fun () ->
            test <@ Io.File_Exists file @>
            test <@ Io.File_ReadAllText file = text @>
            test <@ Io.File_ReadAllText(file, Encoding.UTF8) = text @>
            test <@ Io.File_ReadAllLines file = File.ReadAllLines file @>
            test <@ Io.File_ReadAllBytes file = File.ReadAllBytes file @>
            test <@ List.ofSeq (Io.File_ReadLines file) = List.ofArray (File.ReadAllLines file) @>
            test <@ Io.File_ReadAllLines(file, Encoding.UTF8) = File.ReadAllLines file @>
            test <@ List.ofSeq (Io.File_ReadLines(file, Encoding.UTF8)) = List.ofArray (File.ReadAllLines file) @>
            test <@ Io.File_ReadAllTextAsync(file, Encoding.UTF8, ct).Result = text @>
            test <@ Io.File_ReadAllLinesAsync(file, Encoding.UTF8, ct).Result = File.ReadAllLines file @>

            do
                use r = Io.StreamReader_ctor(file, Encoding.UTF8)
                test <@ r.ReadToEnd() = text @>

            // XML loaded by path: the solution file is XML.
            let xml = XDocument.Load(solution).ToString()
            test <@ Io.XDocument_Load(solution).ToString() = xml @>
            test <@ Io.XDocument_Load(solution, LoadOptions.None).ToString() = xml @>
            test <@ Io.XElement_Load(solution).ToString() = xml @>
            test <@ Io.XElement_Load(solution, LoadOptions.None).ToString() = xml @>

            for create in
                [ fun () -> Io.XmlReader_Create solution
                  fun () -> Io.XmlReader_Create(solution, Xml.XmlReaderSettings()) ] do
                use r = create ()
                test <@ r.MoveToContent() = Xml.XmlNodeType.Element @>

            let doc = Xml.XmlDocument()
            Io.XmlDocument_Load(doc, solution)
            test <@ not (isNull doc.DocumentElement) @>

            // One at a time, touching nothing else: File.Open(path, mode) shares nothing.
            for opener in
                [ fun () -> Io.File_OpenRead file
                  fun () -> Io.File_Open(file, FileMode.Open)
                  fun () -> Io.File_Open(file, FileMode.Open, FileAccess.Read)
                  fun () -> Io.File_Open(file, FileMode.Open, FileAccess.Read, FileShare.Read)
                  fun () -> Io.FileStream_ctor(file, FileMode.Open)
                  fun () -> Io.FileStream_ctor(file, FileMode.Open, FileAccess.Read)
                  fun () -> Io.FileStream_ctor(file, FileMode.Open, FileAccess.Read, FileShare.Read)
                  fun () -> Io.FileInfo_OpenRead(FileInfo file) ] do
                use s = opener ()
                test <@ s.Length = size @>

            for opener in
                [ fun () -> Io.File_OpenText file
                  fun () -> Io.StreamReader_ctor file
                  fun () -> Io.FileInfo_OpenText(FileInfo file) ] do
                use r = opener ()
                test <@ r.ReadToEnd() = text @>

            test <@ Io.File_ReadAllTextAsync(file, ct).Result = text @>
            test <@ Io.File_ReadAllLinesAsync(file, ct).Result = File.ReadAllLines file @>
            test <@ Io.File_ReadAllBytesAsync(file, ct).Result = File.ReadAllBytes file @>
            test <@ Io.Directory_Exists root @>
            test <@ Io.FileInfo_get_Exists(FileInfo file) @>
            test <@ Io.DirectoryInfo_get_Exists(DirectoryInfo root) @>
            test <@ Io.FileSystemInfo_get_Exists(FileInfo file) @>
            test <@ Io.FileSystemInfo_get_Exists(DirectoryInfo root) @>
            test <@ Io.Path_Exists file @>

            // A destination that may be overwritten is no input; one that may not is probed.
            Io.File_Copy(file, copied)
            Io.File_Copy(file, Path.Combine(scratch, "over.txt"), true)
            test <@ File.ReadAllText copied = text @>
            let viaInfo = Path.Combine(scratch, "copied-info.txt")
            test <@ Io.FileInfo_CopyTo(FileInfo file, viaInfo).FullName = viaInfo @>
            test <@ Io.FileInfo_CopyTo(FileInfo file, viaInfo, true).FullName = viaInfo @>
            File.Delete(Path.Combine(scratch, "over.txt"))
            File.Delete copied
            File.Delete viaInfo

            let all = SearchOption.TopDirectoryOnly
            test <@ Io.Directory_GetFiles root = Directory.GetFiles root @>
            test <@ Io.Directory_GetFiles(root, "*.json") = Directory.GetFiles(root, "*.json") @>
            test <@ Io.Directory_GetFiles(root, "*.json", all) = Directory.GetFiles(root, "*.json", all) @>
            test <@ List.ofSeq (Io.Directory_EnumerateFiles root) = List.ofSeq (Directory.EnumerateFiles root) @>

            test
                <@
                    List.ofSeq (Io.Directory_EnumerateFiles(root, "*.json")) = List.ofSeq (
                        Directory.EnumerateFiles(root, "*.json")
                    )
                @>

            test
                <@
                    List.ofSeq (Io.Directory_EnumerateFiles(root, "*.json", all)) = List.ofSeq (
                        Directory.EnumerateFiles(root, "*.json", all)
                    )
                @>

            test <@ Io.Directory_GetDirectories root = Directory.GetDirectories root @>
            test <@ Io.Directory_GetDirectories(root, "s*") = Directory.GetDirectories(root, "s*") @>
            test <@ Io.Directory_GetDirectories(root, "s*", all) = Directory.GetDirectories(root, "s*", all) @>

            test
                <@
                    List.ofSeq (Io.Directory_EnumerateDirectories root) = List.ofSeq (
                        Directory.EnumerateDirectories root
                    )
                @>

            test
                <@
                    List.ofSeq (Io.Directory_EnumerateDirectories(root, "s*")) = List.ofSeq (
                        Directory.EnumerateDirectories(root, "s*")
                    )
                @>

            test
                <@
                    List.ofSeq (Io.Directory_EnumerateDirectories(root, "s*", all)) = List.ofSeq (
                        Directory.EnumerateDirectories(root, "s*", all)
                    )
                @>

            let entries = List.ofSeq (Directory.EnumerateFileSystemEntries root)
            test <@ Io.Directory_GetFileSystemEntries root = Directory.GetFileSystemEntries root @>

            test
                <@ Io.Directory_GetFileSystemEntries(root, "*.json") = Directory.GetFileSystemEntries(root, "*.json") @>

            test
                <@
                    Io.Directory_GetFileSystemEntries(root, "*.json", all) = Directory.GetFileSystemEntries(
                        root,
                        "*.json",
                        all
                    )
                @>

            test <@ List.ofSeq (Io.Directory_EnumerateFileSystemEntries root) = entries @>

            test
                <@
                    List.ofSeq (Io.Directory_EnumerateFileSystemEntries(root, "*.json")) = List.ofSeq (
                        Directory.EnumerateFileSystemEntries(root, "*.json")
                    )
                @>

            test
                <@
                    List.ofSeq (Io.Directory_EnumerateFileSystemEntries(root, "*.json", all)) = List.ofSeq (
                        Directory.EnumerateFileSystemEntries(root, "*.json", all)
                    )
                @>

            let di = DirectoryInfo root

            let names (fs: FileInfo seq) =
                fs |> Seq.map (fun f -> f.FullName) |> List.ofSeq

            test <@ names (Io.DirectoryInfo_GetFiles di) = names (di.GetFiles()) @>
            test <@ names (Io.DirectoryInfo_GetFiles(di, "*.json")) = names (di.GetFiles "*.json") @>
            test <@ names (Io.DirectoryInfo_GetFiles(di, "*.json", all)) = names (di.GetFiles("*.json", all)) @>
            test <@ names (Io.DirectoryInfo_EnumerateFiles di) = names (di.EnumerateFiles()) @>
            test <@ names (Io.DirectoryInfo_EnumerateFiles(di, "*.json")) = names (di.EnumerateFiles "*.json") @>

            test
                <@
                    names (Io.DirectoryInfo_EnumerateFiles(di, "*.json", all)) = names (
                        di.EnumerateFiles("*.json", all)
                    )
                @>

            // A listing that recurses is its own kind: its input is the whole tree.
            test
                <@
                    // FSHW-WALK-001 ok: the recursing shim is what is tested, on an empty
                    // directory this test made.
                    Io.Directory_GetFiles(scratch, "*", SearchOption.AllDirectories)
                    |> Array.isEmpty
                @>

            // A stream opened for writing is noted too: over-approximating is sound.
            do
                use w = Io.FileStream_ctor(written, FileMode.Create)
                w.WriteByte 1uy)
    finally
        Directory.Delete(scratch, true)
        Directory.Delete(inputDir, true)

    test
        <@
            inputsOf (state.CurrentScope()) = set
                [ "read", file
                  "read", solution
                  "exists-file", file
                  "exists-dir", root
                  "exists", file
                  "exists", copied
                  "exists", Path.Combine(scratch, "copied-info.txt")
                  "list", root
                  "list-deep", scratch
                  "read", written ]
        @>

[<Fact>]
let ``every overload shim notes its input and does what the original does`` () =
    let root = Fixtures.repoRoot
    let file = Path.Combine(root, "global.json")
    let text = File.ReadAllText file
    let size = FileInfo(file).Length
    let state = recorderWithRoot root
    state.EnterScope "T:overloads"
    let ct = CancellationToken.None
    let options = EnumerationOptions()

    let deep =
        // FSHW-WALK-001 ok: the recursing shim is what is tested, and skipping reparse points
        // keeps the walk out of every symlinked directory.
        EnumerationOptions(RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint)

    let srcDir = Path.Combine(root, "src")
    let di = DirectoryInfo srcDir

    withRecorder state (fun () ->
        // Each listing shim against the original called with the same arguments.
        let listings: (string * (unit -> Collections.IEnumerable) * (unit -> Collections.IEnumerable)) list =
            [ "Directory.GetFiles",
              (fun () -> Io.Directory_GetFiles(root, "*", options)),
              (fun () -> Directory.GetFiles(root, "*", options))
              "Directory.EnumerateFiles",
              (fun () -> Io.Directory_EnumerateFiles(root, "*", options)),
              (fun () -> Directory.EnumerateFiles(root, "*", options))
              "Directory.GetDirectories",
              (fun () -> Io.Directory_GetDirectories(root, "*", options)),
              (fun () -> Directory.GetDirectories(root, "*", options))
              "Directory.EnumerateDirectories",
              (fun () -> Io.Directory_EnumerateDirectories(root, "*", options)),
              (fun () -> Directory.EnumerateDirectories(root, "*", options))
              "Directory.GetFileSystemEntries",
              (fun () -> Io.Directory_GetFileSystemEntries(root, "*", options)),
              (fun () -> Directory.GetFileSystemEntries(root, "*", options))
              "Directory.EnumerateFileSystemEntries",
              (fun () -> Io.Directory_EnumerateFileSystemEntries(srcDir, "*", deep)),
              (fun () -> Directory.EnumerateFileSystemEntries(srcDir, "*", deep))
              "DirectoryInfo.GetDirectories",
              (fun () -> Io.DirectoryInfo_GetDirectories di),
              (fun () -> di.GetDirectories())
              "DirectoryInfo.GetDirectories(p)",
              (fun () -> Io.DirectoryInfo_GetDirectories(di, "*")),
              (fun () -> di.GetDirectories "*")
              "DirectoryInfo.EnumerateDirectories(p, o)",
              (fun () -> Io.DirectoryInfo_EnumerateDirectories(di, "*", SearchOption.TopDirectoryOnly)),
              (fun () -> di.EnumerateDirectories("*", SearchOption.TopDirectoryOnly))
              "DirectoryInfo.GetFileSystemInfos",
              (fun () -> Io.DirectoryInfo_GetFileSystemInfos di),
              (fun () -> di.GetFileSystemInfos())
              "DirectoryInfo.EnumerateFileSystemInfos(p)",
              (fun () -> Io.DirectoryInfo_EnumerateFileSystemInfos(di, "*")),
              (fun () -> di.EnumerateFileSystemInfos "*")
              "DirectoryInfo.GetFiles(p, options)",
              (fun () -> Io.DirectoryInfo_GetFiles(di, "*", options)),
              (fun () -> di.GetFiles("*", options))
              "DirectoryInfo.GetDirectories() [all]",
              (fun () -> Io.DirectoryInfo_GetDirectories di),
              (fun () -> di.GetDirectories())
              "DirectoryInfo.GetDirectories(p) [all]",
              (fun () -> Io.DirectoryInfo_GetDirectories(di, "*")),
              (fun () -> di.GetDirectories "*")
              "DirectoryInfo.GetDirectories(p, o) [all]",
              (fun () -> Io.DirectoryInfo_GetDirectories(di, "*", SearchOption.TopDirectoryOnly)),
              (fun () -> di.GetDirectories("*", SearchOption.TopDirectoryOnly))
              "DirectoryInfo.EnumerateDirectories() [all]",
              (fun () -> Io.DirectoryInfo_EnumerateDirectories di),
              (fun () -> di.EnumerateDirectories())
              "DirectoryInfo.EnumerateDirectories(p) [all]",
              (fun () -> Io.DirectoryInfo_EnumerateDirectories(di, "*")),
              (fun () -> di.EnumerateDirectories "*")
              "DirectoryInfo.EnumerateDirectories(p, o) [all]",
              (fun () -> Io.DirectoryInfo_EnumerateDirectories(di, "*", SearchOption.TopDirectoryOnly)),
              (fun () -> di.EnumerateDirectories("*", SearchOption.TopDirectoryOnly))
              "DirectoryInfo.GetFileSystemInfos() [all]",
              (fun () -> Io.DirectoryInfo_GetFileSystemInfos di),
              (fun () -> di.GetFileSystemInfos())
              "DirectoryInfo.GetFileSystemInfos(p) [all]",
              (fun () -> Io.DirectoryInfo_GetFileSystemInfos(di, "*")),
              (fun () -> di.GetFileSystemInfos "*")
              "DirectoryInfo.GetFileSystemInfos(p, o) [all]",
              (fun () -> Io.DirectoryInfo_GetFileSystemInfos(di, "*", SearchOption.TopDirectoryOnly)),
              (fun () -> di.GetFileSystemInfos("*", SearchOption.TopDirectoryOnly))
              "DirectoryInfo.EnumerateFileSystemInfos() [all]",
              (fun () -> Io.DirectoryInfo_EnumerateFileSystemInfos di),
              (fun () -> di.EnumerateFileSystemInfos())
              "DirectoryInfo.EnumerateFileSystemInfos(p) [all]",
              (fun () -> Io.DirectoryInfo_EnumerateFileSystemInfos(di, "*")),
              (fun () -> di.EnumerateFileSystemInfos "*")
              "DirectoryInfo.EnumerateFileSystemInfos(p, o) [all]",
              (fun () -> Io.DirectoryInfo_EnumerateFileSystemInfos(di, "*", SearchOption.TopDirectoryOnly)),
              (fun () -> di.EnumerateFileSystemInfos("*", SearchOption.TopDirectoryOnly))
              "DirectoryInfo.GetFiles(p, options) [all]",
              (fun () -> Io.DirectoryInfo_GetFiles(di, "*", options)),
              (fun () -> di.GetFiles("*", options))
              "DirectoryInfo.EnumerateFiles(p, options) [all]",
              (fun () -> Io.DirectoryInfo_EnumerateFiles(di, "*", options)),
              (fun () -> di.EnumerateFiles("*", options))
              "DirectoryInfo.GetDirectories(p, options) [all]",
              (fun () -> Io.DirectoryInfo_GetDirectories(di, "*", options)),
              (fun () -> di.GetDirectories("*", options))
              "DirectoryInfo.EnumerateDirectories(p, options) [all]",
              (fun () -> Io.DirectoryInfo_EnumerateDirectories(di, "*", options)),
              (fun () -> di.EnumerateDirectories("*", options))
              "DirectoryInfo.GetFileSystemInfos(p, options) [all]",
              (fun () -> Io.DirectoryInfo_GetFileSystemInfos(di, "*", options)),
              (fun () -> di.GetFileSystemInfos("*", options))
              "DirectoryInfo.EnumerateFileSystemInfos(p, options) [all]",
              (fun () -> Io.DirectoryInfo_EnumerateFileSystemInfos(di, "*", options)),
              (fun () -> di.EnumerateFileSystemInfos("*", options))
              "DirectoryInfo.GetDirectories(p, options)",
              (fun () -> Io.DirectoryInfo_GetDirectories(di, "*", options)),
              (fun () -> di.GetDirectories("*", options)) ]

        let entries (xs: Collections.IEnumerable) =
            xs
            |> Seq.cast<obj>
            |> Seq.map (fun x ->
                match x with
                | :? FileSystemInfo as i -> i.Name
                | other -> Path.GetFileName(string other))
            |> Seq.sort
            |> List.ofSeq

        for name, shim, original in listings do
            let got = name, entries (shim ())
            let expected = name, entries (original ())
            test <@ got = expected @>

        for opener in
            [ fun () -> Io.FileStream_ctor(file, FileMode.Open, FileAccess.Read, FileShare.Read, 4096)
              fun () -> Io.FileStream_ctor(file, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, false)
              fun () ->
                  Io.FileStream_ctor(file, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.None)
              fun () -> Io.FileStream_ctor(file, FileStreamOptions(Mode = FileMode.Open, Access = FileAccess.Read))
              fun () -> Io.FileInfo_Open(FileInfo file, FileMode.Open)
              fun () -> Io.FileInfo_Open(FileInfo file, FileMode.Open, FileAccess.Read)
              fun () -> Io.FileInfo_Open(FileInfo file, FileMode.Open, FileAccess.Read, FileShare.Read)
              fun () ->
                  Io.FileInfo_Open(FileInfo file, FileStreamOptions(Mode = FileMode.Open, Access = FileAccess.Read)) ] do
            use s = opener ()
            test <@ s.Length = size @>

        for reader in
            [ fun () -> Io.StreamReader_ctor(file, true)
              fun () -> Io.StreamReader_ctor(file, Encoding.UTF8, true)
              fun () -> Io.StreamReader_ctor(file, Encoding.UTF8, true, 1024)
              fun () -> Io.StreamReader_ctor(file, FileStreamOptions(Mode = FileMode.Open, Access = FileAccess.Read))
              fun () ->
                  Io.StreamReader_ctor(
                      file,
                      Encoding.UTF8,
                      true,
                      FileStreamOptions(Mode = FileMode.Open, Access = FileAccess.Read)
                  ) ] do
            use r = reader ()
            test <@ r.ReadToEnd() = text @>

        do
            use handle =
                Io.File_OpenHandle(file, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.None, 0L)

            test <@ RandomAccess.GetLength handle = size @>

        let lines (xs: Collections.Generic.IAsyncEnumerable<string>) =
            let e = xs.GetAsyncEnumerator ct
            let acc = ResizeArray<string>()

            while e.MoveNextAsync().AsTask().Result do
                acc.Add e.Current

            List.ofSeq acc

        test <@ lines (Io.File_ReadLinesAsync(file, ct)) = List.ofArray (File.ReadAllLines file) @>
        test <@ lines (Io.File_ReadLinesAsync(file, Encoding.UTF8, ct)) = List.ofArray (File.ReadAllLines file) @>)

    test <@ inputsOf (state.CurrentScope()) = set [ "list", root; "list-deep", srcDir; "list", srcDir; "read", file ] @>

[<Fact>]
let ``every metadata shim notes a metadata read and returns what the original returns`` () =
    let root = Fixtures.repoRoot
    let file = Path.Combine(root, "global.json")
    let dir = Path.Combine(root, "src")
    let fi = FileInfo file
    let di = DirectoryInfo dir
    let state = recorderWithRoot root
    state.EnterScope "T:meta"

    withRecorder state (fun () ->
        let pairs: (string * (unit -> obj) * (unit -> obj)) list =
            [ "File.GetLastWriteTime",
              (fun () -> box (Io.File_GetLastWriteTime file)),
              (fun () -> box (File.GetLastWriteTime file))
              "File.GetLastWriteTimeUtc",
              (fun () -> box (Io.File_GetLastWriteTimeUtc file)),
              (fun () -> box (File.GetLastWriteTimeUtc file))
              "File.GetCreationTime",
              (fun () -> box (Io.File_GetCreationTime file)),
              (fun () -> box (File.GetCreationTime file))
              "File.GetCreationTimeUtc",
              (fun () -> box (Io.File_GetCreationTimeUtc file)),
              (fun () -> box (File.GetCreationTimeUtc file))
              "File.GetLastAccessTime",
              (fun () -> box (Io.File_GetLastAccessTime file)),
              (fun () -> box (File.GetLastAccessTime file))
              "File.GetLastAccessTimeUtc",
              (fun () -> box (Io.File_GetLastAccessTimeUtc file)),
              (fun () -> box (File.GetLastAccessTimeUtc file))
              "File.GetAttributes",
              (fun () -> box (Io.File_GetAttributes file)),
              (fun () -> box (File.GetAttributes file))
              "Directory.GetLastWriteTime",
              (fun () -> box (Io.Directory_GetLastWriteTime dir)),
              (fun () -> box (Directory.GetLastWriteTime dir))
              "Directory.GetLastWriteTimeUtc",
              (fun () -> box (Io.Directory_GetLastWriteTimeUtc dir)),
              (fun () -> box (Directory.GetLastWriteTimeUtc dir))
              "Directory.GetCreationTime",
              (fun () -> box (Io.Directory_GetCreationTime dir)),
              (fun () -> box (Directory.GetCreationTime dir))
              "Directory.GetCreationTimeUtc",
              (fun () -> box (Io.Directory_GetCreationTimeUtc dir)),
              (fun () -> box (Directory.GetCreationTimeUtc dir))
              "FileSystemInfo.LastWriteTime",
              (fun () -> box (Io.FileSystemInfo_get_LastWriteTime di)),
              (fun () -> box di.LastWriteTime)
              "FileSystemInfo.LastWriteTimeUtc",
              (fun () -> box (Io.FileSystemInfo_get_LastWriteTimeUtc fi)),
              (fun () -> box fi.LastWriteTimeUtc)
              "FileSystemInfo.CreationTime",
              (fun () -> box (Io.FileSystemInfo_get_CreationTime fi)),
              (fun () -> box fi.CreationTime)
              "FileSystemInfo.CreationTimeUtc",
              (fun () -> box (Io.FileSystemInfo_get_CreationTimeUtc di)),
              (fun () -> box di.CreationTimeUtc)
              "FileSystemInfo.Attributes",
              (fun () -> box (Io.FileSystemInfo_get_Attributes fi)),
              (fun () -> box fi.Attributes)
              "FileInfo.Length", (fun () -> box (Io.FileInfo_get_Length fi)), (fun () -> box fi.Length)
              "FileInfo.IsReadOnly", (fun () -> box (Io.FileInfo_get_IsReadOnly fi)), (fun () -> box fi.IsReadOnly) ]
            @ (if OperatingSystem.IsWindows() then
                   []
               else
                   [ "File.GetUnixFileMode",
                     (fun () -> box (Io.File_GetUnixFileMode file)),
                     (fun () -> box (File.GetUnixFileMode file))
                     "FileSystemInfo.UnixFileMode",
                     (fun () -> box (Io.FileSystemInfo_get_UnixFileMode fi)),
                     (fun () -> box fi.UnixFileMode) ])

        for name, shim, original in pairs do
            let got = name, shim ()
            let expected = name, original ()
            test <@ got = expected @>)

    test <@ inputsOf (state.CurrentScope()) = set [ "meta", file; "meta", dir ] @>

[<Fact>]
let ``every environment shim notes what it read and returns what the original returns`` () =
    let state = recorderWithRoot Fixtures.repoRoot
    let machine = EnvironmentVariableTarget.Machine

    /// What one read noted, on a scope of its own.
    let notedBy (key: string) (read: unit -> unit) =
        state.EnterScope key
        withRecorder state read
        inputsOf (state.CurrentScope())

    let path = Environment.GetEnvironmentVariable "PATH"

    let one =
        notedBy "T:one" (fun () ->
            test <@ EnvironmentShims.Environment_GetEnvironmentVariable "PATH" = path @>

            test
                <@
                    EnvironmentShims.Environment_GetEnvironmentVariable("LANG", EnvironmentVariableTarget.Process) = Environment.GetEnvironmentVariable
                        "LANG"
                @>

            test
                <@
                    EnvironmentShims.Environment_ExpandEnvironmentVariables "a%PATH%b" = Environment.ExpandEnvironmentVariables
                        "a%PATH%b"
                @>)

    test <@ one = set [ "env", "PATH"; "env", "LANG" ] @>

    let expanding (text: string) =
        notedBy $"T:expand %s{text}" (fun () -> EnvironmentShims.Environment_ExpandEnvironmentVariables text |> ignore)

    // Only the name of a variable that is set is noted, never other text, which may be secret.
    test <@ expanding "a%HOME%b%PATH%c" = set [ "env", "HOME"; "env", "PATH" ] @>

    test
        <@
            expanding "a%%b" = Set.empty
            && expanding "50%" = Set.empty
            && expanding "text" = Set.empty
        @>
    // Null is refused as the original refuses it, and reads nothing.
    let refusedNull =
        notedBy "T:expand-null" (fun () ->
            raises<ArgumentNullException> <@ EnvironmentShims.Environment_ExpandEnvironmentVariables null @>)

    test <@ refusedNull = Set.empty @>
    // Text that would be expanded were it a variable leaves the trace incomplete.
    test <@ expanding "%FX_NEVER_SET%HOME%" = set [ "env-all", "*"; "env", "HOME" ] @>

    let wholeReads: (string * (unit -> unit)) list =
        [ "T:all", (fun () -> test <@ EnvironmentShims.Environment_GetEnvironmentVariables().Contains "PATH" @>)
          "T:all-target",
          (fun () ->
              test
                  <@
                      EnvironmentShims.Environment_GetEnvironmentVariables(EnvironmentVariableTarget.Process).Contains
                          "PATH"
                  @>)
          "T:machine",
          (fun () ->
              test
                  <@
                      EnvironmentShims.Environment_GetEnvironmentVariable("PATH", machine) = Environment
                          .GetEnvironmentVariable("PATH", machine)
                  @>) ]

    for key, read in wholeReads do
        test <@ notedBy key read = set [ "env-all", "*" ] @>

[<Fact>]
let ``environment shims are inert with no recorder, and refuse null as the originals do`` () =
    withRecorder null (fun () ->
        test <@ EnvironmentShims.Environment_GetEnvironmentVariables().Count > 0 @>
        test <@ not (isNull (EnvironmentShims.Environment_GetEnvironmentVariable "PATH")) @>
        raises<ArgumentNullException> <@ EnvironmentShims.Environment_GetEnvironmentVariable null @>
        raises<ArgumentNullException> <@ EnvironmentShims.Environment_ExpandEnvironmentVariables null @>)

[<Fact>]
let ``file shims are inert with no recorder`` () =
    let file = Path.Combine(Fixtures.repoRoot, "global.json")
    withRecorder null (fun () -> test <@ Io.File_Exists file @>)

[<Fact>]
let ``a started child inherits the parent scope and is noted with its pid and the executable as started`` () =
    let state = recorderWithRoot Fixtures.repoRoot
    state.EnterScope "T:parent"

    let psi =
        ProcessStartInfo("/bin/echo", "hi", UseShellExecute = false, RedirectStandardOutput = true)

    let injected = ProcessShims.PrepareWith(state, psi)
    test <@ injected && psi.Environment.[Contract.ParentScopeEnv] = "T:parent" @>
    use p = Process.Start psi
    ProcessShims.RecordWith(state, p, injected)
    p.WaitForExit()
    let struct (pid, file, env) = state.CurrentScope().Children |> Seq.exactlyOne
    // The executable as the start named it, so ingestion can tell a system binary from a
    // repository file of the same name (AUTOMATION-1496).
    test <@ pid = p.Id && file = "/bin/echo" && env @>

[<Fact>]
let ``a child sent to another dump directory starts its own trace, outside the parent's scope`` () =
    let state = recorderWithRoot Fixtures.repoRoot
    state.EnterScope "T:parent"

    let child (out: string) =
        let psi = ProcessStartInfo("/bin/echo", UseShellExecute = false)
        psi.Environment.[Contract.OutEnv] <- out
        psi.Environment.[Contract.ParentScopeEnv] <- "T:stale"
        psi

    let elsewhere = child "/another/run/dumps"
    test <@ not (ProcessShims.PrepareWith(state, elsewhere, "/this/run/dumps")) @>
    test <@ not (elsewhere.Environment.ContainsKey Contract.ParentScopeEnv) @>
    let sameRun = child "/this/run/dumps"
    test <@ ProcessShims.PrepareWith(state, sameRun, "/this/run/dumps") @>
    test <@ sameRun.Environment.[Contract.ParentScopeEnv] = "T:parent" @>

[<Fact>]
let ``a shell-executed child cannot inherit and is noted as such`` () =
    let state = recorderWithRoot Fixtures.repoRoot
    state.EnterScope "T:parent"
    test <@ not (ProcessShims.PrepareWith(state, ProcessStartInfo("/bin/echo", UseShellExecute = true))) @>

[<Fact>]
let ``with no recorder a child is neither prepared nor noted`` () =
    let psi = ProcessStartInfo("/bin/echo")
    test <@ not (ProcessShims.PrepareWith(null, psi)) @>
    test <@ not (psi.Environment.ContainsKey Contract.ParentScopeEnv) @>
    ProcessShims.RecordWith(null, null, false)
    let state = RecorderState(8, None, null)
    ProcessShims.RecordWith(state, null, false)
    test <@ state.Scopes |> Seq.forall (fun s -> s.Children.IsEmpty) @>

[<Fact>]
let ``a process that did not start is not noted`` () =
    let state = RecorderState(8, None, null)
    use p = new Process(StartInfo = ProcessStartInfo "/bin/echo")
    test <@ not (ProcessShims.StartWith(state, p, (fun _ -> false))) @>
    test <@ state.Scopes |> Seq.forall (fun s -> s.Children.IsEmpty) @>

[<Fact>]
let ``every Process.Start shim starts the child in the current scope`` () =
    let state = recorderWithRoot Fixtures.repoRoot
    state.EnterScope "T:spawn"
    let started = ResizeArray<Process>()

    withRecorder state (fun () ->
        started.Add(ProcessShims.Process_Start(ProcessStartInfo("/bin/echo", "a", RedirectStandardOutput = true)))
        started.Add(ProcessShims.Process_Start "/usr/bin/true")
        started.Add(ProcessShims.Process_Start("/usr/bin/true", "a"))
        started.Add(ProcessShims.Process_Start("/usr/bin/true", [ "a"; "b" ] :> seq<string>))
        let p = new Process(StartInfo = ProcessStartInfo "/usr/bin/true")
        test <@ ProcessShims.Process_Start p @>
        started.Add p)

    for p in started do
        p.WaitForExit()
        p.Dispose()

    let children =
        state.CurrentScope().Children
        |> Seq.map (fun (struct (_, file, env)) -> file, env)
        |> List.ofSeq

    test
        <@
            children = [ "/bin/echo", true
                         "/usr/bin/true", true
                         "/usr/bin/true", true
                         "/usr/bin/true", true
                         "/usr/bin/true", true ]
        @>

/// A throwaway module with one method whose body calls every shape the pass must handle.
let private syntheticModule () =
    let m =
        ModuleDefinition.CreateModule("Synthetic", ModuleParameters(Kind = ModuleKind.Dll))

    let t =
        TypeDefinition("Syn", "C", TypeAttributes.Public ||| TypeAttributes.Class, m.TypeSystem.Object)

    m.Types.Add t

    let meth =
        MethodDefinition("M", MethodAttributes.Public ||| MethodAttributes.Static, m.TypeSystem.Void)

    t.Methods.Add meth
    let il = meth.Body.GetILProcessor()
    let imp (mi: MethodBase) = m.ImportReference mi
    let readAll = typeof<File>.GetMethod("ReadAllText", [| typeof<string> |])
    il.Emit(OpCodes.Ldstr, "a")
    il.Emit(OpCodes.Call, imp readAll)
    il.Emit(OpCodes.Pop)
    il.Emit(OpCodes.Ldstr, "b")
    il.Emit(OpCodes.Call, imp readAll)
    il.Emit(OpCodes.Pop)
    il.Emit(OpCodes.Ldstr, "c")
    il.Emit(OpCodes.Newobj, imp (typeof<FileInfo>.GetConstructor [| typeof<string> |]))
    il.Emit(OpCodes.Callvirt, imp (typeof<FileSystemInfo>.GetMethod "get_Exists"))
    il.Emit(OpCodes.Pop)
    il.Emit(OpCodes.Ldstr, "d")
    il.Emit(OpCodes.Ldc_I4_3)
    il.Emit(OpCodes.Newobj, imp (typeof<FileStream>.GetConstructor [| typeof<string>; typeof<FileMode> |]))
    il.Emit(OpCodes.Pop)
    il.Emit(OpCodes.Ldftn, imp readAll)
    il.Emit(OpCodes.Pop)
    il.Emit(OpCodes.Ret)
    m, meth

let private recorderSet (m: ModuleDefinition) : Weaver.WeaveSet =
    let recorder = ModuleDefinition.ReadModule(typeof<Probes>.Assembly.Location)

    { Modules = [ m, Full ]
      Alloc = fun _ -> 0
      RecorderMethod =
        fun target typeName name ->
            target.ImportReference(recorder.GetType(typeName).Methods |> Seq.find (fun x -> x.Name = name)) }

[<Fact>]
let ``the pass redirects calls, virtual calls and constructors, and nothing else`` () =
    let m, meth = syntheticModule ()
    let set = recorderSet m
    let pass = Redirects.pass ()
    pass.Prepare set
    test <@ pass.Rewrite(set, m, Full, meth) @>

    let calls =
        meth.Body.Instructions
        |> Seq.choose (fun i ->
            match i.Operand with
            | :? MethodReference as r -> Some(i.OpCode.Name, r.DeclaringType.FullName + "::" + r.Name)
            | _ -> None)
        |> List.ofSeq

    test
        <@
            calls = [ "call", "TestPrune.Trace.Recorder.Io::File_ReadAllText"
                      "call", "TestPrune.Trace.Recorder.Io::File_ReadAllText"
                      "newobj", "System.IO.FileInfo::.ctor"
                      "call", "TestPrune.Trace.Recorder.Io::FileSystemInfo_get_Exists"
                      "call", "TestPrune.Trace.Recorder.Io::FileStream_ctor"
                      // A method pointer is left alone: a shim's delegate would bind differently.
                      "ldftn", "System.IO.File::ReadAllText" ]
        @>

    // Nothing left to redirect the second time round.
    test <@ not (pass.Rewrite(set, m, Full, meth)) @>

[<Fact>]
let ``the woven driver's file read lands in its scope`` () =
    let dir, r = WeaverTests.weaveFx [ Redirects.pass () ]

    try
        let out = Path.Combine(dir, "traces")

        let code, output =
            Launch.run
                (Path.Combine(dir, "FxDriver"))
                []
                [ Contract.OutEnv, out
                  Contract.IdsEnv, string r.Manifest.IdCount
                  Contract.RepoRootEnv, Fixtures.repoRoot ]
                dir
                (TimeSpan.FromMinutes 1.0)

        test <@ code = 0 @>
        ignore output
        let dumps, _ = DumpReader.readDirectory out

        let scope =
            dumps
            |> List.collect (fun d -> d.Scopes)
            |> List.find (fun s -> s.Key = "T:fileRead")

        test
            <@
                scope.Inputs
                |> List.exists (fun i -> i.Kind = FileRead && i.Path = Path.Combine(Fixtures.repoRoot, "global.json"))
            @>
    finally
        WeaverTests.deleteScratch dir
