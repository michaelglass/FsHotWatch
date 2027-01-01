/// A file a test declares with `[<DependsOnFile>]` or `[<DependsOnGlob>]` is an input of the
/// verdict wherever it lives (AUTOMATION-1597): an edit to it moves every tree identity a
/// green is replayed by, and the watchers report it without a forced scan. A file nothing
/// declares stays unknown.
module FsHotWatch.Tests.DeclaredTestInputsTests

open System
open System.IO
open Xunit
open Swensen.Unquote
open FsHotWatch
open FsHotWatch.DeclaredTestInputs
open FsHotWatch.Events
open FsHotWatch.Watcher
open FsHotWatch.Tests.TestHelpers

let private write (root: string) (rel: string) (text: string) =
    let path = Path.Combine(root, rel)
    Directory.CreateDirectory(Path.GetDirectoryName path) |> ignore
    File.WriteAllText(path, text)
    path

let private testsDeclaring (attribute: string) =
    $"module P.Tests\n\nopen TestPrune\n\n[<%s{attribute}>]\ntype DataTests() =\n    member _.Reads() = ()\n"

let private declaredBy (sources: string list) =
    withTempDir "declared-read" (fun root ->
        sources
        |> List.mapi (fun i text -> write root $"tests/P/T%d{i}.fs" text)
        |> ofFiles)

// --- Reading declarations ---

[<Theory>]
[<InlineData("""DependsOnFile("data/x.json")""")>]
[<InlineData("""DependsOnFile "data/x.json" """)>]
[<InlineData("""DependsOnFileAttribute("./data/x.json")""")>]
[<InlineData("""TestPrune.DependsOnFile("data/x.json")""")>]
[<InlineData("""Trait("a", "b"); DependsOnFile(@"data\x.json")""")>]
[<InlineData("DependsOnFile(\"\"\"data/x.json\"\"\")")>]
[<InlineData("""DependsOnFile("data/" + "x.json")""")>]
let ``a file declaration is read however it is spelled`` (attribute: string) =
    let declared = declaredBy [ testsDeclaring attribute ]
    test <@ declared.Declarations = [ Declaration.File "data/x.json" ] @>
    test <@ List.isEmpty declared.Unreadable @>

[<Fact>]
let ``a literal defined in another file is resolved`` () =
    let declared =
        declaredBy
            [ "module P.Paths\n\n[<Literal>]\nlet Root = \"data\"\n\n[<Literal>]\nlet All: string = Root + \"/*.json\"\n"
              testsDeclaring "DependsOnGlob(Paths.All)" ]

    test <@ declared.Declarations = [ Declaration.Glob "data/*.json" ] @>
    test <@ List.isEmpty declared.Unreadable @>

[<Fact>]
let ``text that only mentions a declaration declares nothing`` () =
    let declared =
        declaredBy
            [ "// [<DependsOnFile(\"a\")>]\n(* [<DependsOnFile(\"b\")>] (* nested *) [<DependsOnFile(\"c\")>] *)\nlet s = \"[<DependsOnFile('d')>]\"\nlet q = '\"'\nlet t = \"\"\"[<DependsOnFile(\"e\")>]\"\"\"\n" ]

    test <@ declared = { Declarations = []; Unreadable = [] } @>

/// A watcher reads sources mid-edit, so half a token must neither throw nor hide the rest.
[<Theory>]
[<InlineData("let s = \"open")>]
[<InlineData("let s = @\"open")>]
[<InlineData("let s = \"\"\"open")>]
[<InlineData("(* open")>]
[<InlineData("let ``open")>]
[<InlineData("// no newline")>]
[<InlineData("let c = '\\")>]
[<InlineData("let c = '")>]
[<InlineData("let i = $")>]
[<InlineData("let name")>]
[<InlineData("[<")>]
[<InlineData("[<Literal")>]
[<InlineData("[<Literal>]")>]
[<InlineData("[<Literal>]\nlet Port = 80")>]
let ``a half-typed source declares what comes before the break`` (broken: string) =
    let declared =
        declaredBy [ testsDeclaring """DependsOnFile("data/x.json")""" + broken ]

    test <@ declared.Declarations = [ Declaration.File "data/x.json" ] @>

[<Fact>]
let ``strings, characters and type variables around a declaration are read past`` () =
    let before =
        "let a = \"q\\\" [< \\n\\t\\r\\\\ \\u0041\"\nlet b = @\"say \"\"[<\"\"\"\nlet c = '\\''\nlet d = '['\nlet id (x: 'a) = x\nlet ``a [< name`` = 1\nlet e = $\"{d}\"\nlet f = (*)\n"

    let declared =
        declaredBy [ before + testsDeclaring """DependsOnFile("data/x.json")""" ]

    test <@ declared.Declarations = [ Declaration.File "data/x.json" ] @>

[<Fact>]
let ``a glob's question mark matches one character of a segment`` () =
    let isMatch = matcher (Declaration.Glob "data/?.json")
    test <@ isMatch "data/x.json" @>
    test <@ not (isMatch "data/xy.json") @>
    test <@ not (isMatch "data//.json") @>

[<Fact>]
let ``a glob ending in a double star matches every file below`` () =
    let isMatch = matcher (Declaration.Glob "data/**")
    test <@ isMatch "data/x.json" @>
    test <@ isMatch "data/deep/x.json" @>
    test <@ not (isMatch "other/x.json") @>

[<Fact>]
let ``literals defined through each other are reported, not followed for ever`` () =
    let declared =
        declaredBy
            [ "[<Literal>]\nlet A = B\n[<Literal>]\nlet B = A\n"
              testsDeclaring "DependsOnFile(A)" ]

    test <@ List.isEmpty declared.Declarations @>
    test <@ declared.Unreadable.Length = 1 @>

[<Theory>]
[<InlineData("DependsOnFile($\"data/x.json\")")>]
[<InlineData("DependsOnFile()")>]
[<InlineData("DependsOnFile(f \"x\")")>]
[<InlineData("DependsOnFile(Elsewhere.Path)")>]
[<InlineData("DependsOnFile(\"../outside.json\")")>]
[<InlineData("DependsOnFile(\"/etc/hosts\")")>]
let ``a declaration that names no file of the repository is reported, not dropped`` (attribute: string) =
    let declared = declaredBy [ testsDeclaring attribute ]
    test <@ List.isEmpty declared.Declarations @>
    test <@ declared.Unreadable.Length = 1 @>

[<Fact>]
let ``an edited source is read again`` () =
    withTempDir "declared-reread" (fun root ->
        let source =
            write root "tests/P/T.fs" (testsDeclaring """DependsOnFile("a.json")""")

        test <@ (ofFiles [ source ]).Declarations = [ Declaration.File "a.json" ] @>

        write root "tests/P/T.fs" (testsDeclaring """DependsOnFile("b.json")""")
        |> ignore

        test <@ (ofFiles [ source ]).Declarations = [ Declaration.File "b.json" ] @>)

// --- The tree identity ---

let private hashOf (root: string) = (TreeHash.compute root []).Hash

/// The tree hash before and after `edit`, in a repository whose one test declares `attribute`.
let private hashesAround (attribute: string) (seed: (string * string) list) (edit: string -> unit) =
    withTempDir "declared-tree" (fun root ->
        write root "tests/P/Tests.fs" (testsDeclaring attribute) |> ignore

        for rel, text in seed do
            write root rel text |> ignore

        let before = hashOf root
        test <@ hashOf root = before @>
        edit root
        before, hashOf root)

let private rewriting rel root = write root rel "edited" |> ignore

[<Theory>]
// At the repository root, under a discovery root, and in build output (named outright).
[<InlineData("""DependsOnFile("data/x.json")""", "data/x.json")>]
[<InlineData("""DependsOnFile("x.json")""", "x.json")>]
[<InlineData("""DependsOnFile("tests/P/x.json")""", "tests/P/x.json")>]
[<InlineData("""DependsOnFile("tests/P/bin/gen.json")""", "tests/P/bin/gen.json")>]
[<InlineData("""DependsOnGlob("data/**/*.json")""", "data/deep/x.json")>]
[<InlineData("""DependsOnGlob("tests/P/obj/*.json")""", "tests/P/obj/gen.json")>]
let ``an edit to a declared file moves the tree hash`` (attribute: string, edited: string) =
    let before, after = hashesAround attribute [ edited, "original" ] (rewriting edited)
    test <@ before <> after @>

[<Theory>]
[<InlineData("""DependsOnFile("data/x.json")""", "data/other.json")>]
[<InlineData("""DependsOnGlob("data/*.json")""", "data/deep/x.json")>]
// A wildcard does not sweep into build output: every build would move the hash.
[<InlineData("""DependsOnGlob("data/**/*.json")""", "data/bin/x.json")>]
let ``a file no declaration names stays out of the tree hash`` (attribute: string, edited: string) =
    let before, after = hashesAround attribute [ edited, "original" ] (rewriting edited)
    test <@ before = after @>

[<Fact>]
let ``a gitignored file is hashed when named and not when a glob sweeps over it`` () =
    let seed = [ ".gitignore", "gen/\n"; "data/gen/x.json", "original" ]
    let edit = rewriting "data/gen/x.json"

    let before, after = hashesAround """DependsOnFile("data/gen/x.json")""" seed edit
    test <@ before <> after @>
    let before, after = hashesAround """DependsOnGlob("data/**/*.json")""" seed edit
    test <@ before = after @>

[<Fact>]
let ``creating and deleting a declared file both move the tree hash`` () =
    let attribute = """DependsOnFile("data/x.json")"""
    let before, after = hashesAround attribute [] (rewriting "data/x.json")
    test <@ before <> after @>

    let before, after =
        hashesAround attribute [ "data/x.json", "original" ] (fun root ->
            File.Delete(Path.Combine(root, "data/x.json")))

    test <@ before <> after @>

[<Fact>]
let ``a declared file outside the roots moves the receipt tree and the evidence key`` () =
    withTempDir "declared-evidence" (fun root ->
        write root "tests/P/Tests.fs" (testsDeclaring """DependsOnFile("data/x.json")""")
        |> ignore

        let identities () =
            (FsHotWatch.TestPrune.InputTrees.ReceiptInputTree.readTree root).Value.Entries,
            (TestEvidenceKey.snapshot root []).Files

        let absentReceipt, absentKey = identities ()
        write root "data/x.json" "original" |> ignore
        let receipt, key = identities ()
        write root "data/x.json" "edited" |> ignore
        let editedReceipt, editedKey = identities ()

        test
            <@
                absentReceipt
                |> List.exists (fun (entry, _) -> entry = SentinelPrefix + "data/x.json")
            @>

        test <@ receipt |> List.exists (fun (entry, _) -> entry = "data/x.json") @>
        test <@ List.distinct [ absentReceipt; receipt; editedReceipt ] |> List.length = 3 @>
        test <@ List.distinct [ absentKey; key; editedKey ] |> List.length = 3 @>)

// --- The watchers ---

/// A repository declaring one file outside the roots, one in build output, and a glob.
let private withWatchedRepo (body: string -> unit) =
    withTempDir "declared-watch" (fun dir ->
        // FSEvents names real paths, and the watcher matches both spellings.
        let root =
            match RepositoryIdentity.canonicalize dir with
            | Ok canonical -> canonical.Value
            | Error e -> failwith $"%A{e}"

        write
            root
            "tests/P/Tests.fs"
            (testsDeclaring
                """DependsOnFile("data/x.json"); DependsOnFile("tests/P/bin/gen.json"); DependsOnGlob("fixtures/**/*.sql")""")
        |> ignore

        for rel in [ "data/x.json"; "data/other.json"; "tests/P/bin/gen.json"; "fixtures/a/q.sql" ] do
            write root rel "original" |> ignore

        body root)

/// `(path, reported)` for each path an edit to which a watcher is asked about.
let private expectations =
    [ "data/x.json", true
      "tests/P/bin/gen.json", true
      "fixtures/a/q.sql", true
      "data/other.json", false ]

type private NullStream() =
    interface IDisposable with
        member _.Dispose() = ()

/// Drive a watcher built by `start`, which returns how to report a file event and a must-scan.
let private checkNative (start: string -> (FileChangeKind -> unit) -> (string -> unit) * (string -> unit)) =
    withWatchedRepo (fun root ->
        let seen = ResizeArray<FileChangeKind>()
        let onFile, onMustScan = start root seen.Add

        let reportedAfter (rel: string) (deliver: unit -> unit) =
            seen.Clear()
            deliver ()
            seen |> Seq.contains (SourceChanged [ Path.Combine(root, rel) ])

        for rel, expected in expectations do
            let path = write root rel "edited"
            test <@ reportedAfter rel (fun () -> onFile path) = expected @>

        // Dropped events: the must-scan looks at the declared files too.
        for rel, expected in expectations do
            write root rel "edited again" |> ignore
            test <@ reportedAfter rel (fun () -> onMustScan root) = expected @>

        // A declaration written while the watcher runs is watched from then on.
        let source =
            write root "tests/P/More.fs" (testsDeclaring """DependsOnFile("data/other.json")""")

        onFile source
        let other = write root "data/other.json" "third"
        test <@ reportedAfter "data/other.json" (fun () -> onFile other) @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``the native watcher reports an edit to a declared file and to no other data file`` () =
    checkNative (fun root onChange ->
        let handlers = ref None

        let native: FileWatcher.NativeStreamFactory =
            fun _ _ onFile onMustScan _ ->
                handlers.Value <- Some(onFile, onMustScan)
                new NullStream()

        FileWatcher.createWithNativeStream root onChange [] 0.05 FileWatcher.NativeStartRetry.none native
        |> ignore

        handlers.Value.Value)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``a pooled session reports an edit to a declared file and to no other data file`` () =
    checkNative (fun root onChange ->
        let handlers = ref None

        let native: SharedWatchPool.NativeFactory =
            fun _ _ onFile onMustScan _ ->
                handlers.Value <- Some(onFile, onMustScan)
                new NullStream()

        let pool =
            SharedWatchPool.WatchPool(native, (fun _ _ _ _ -> failwith "the native stream was expected"))

        pool.Subscribe(root, root, [], 0.05, onChange) |> ignore
        handlers.Value.Value)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``the polling watcher reports an edit to a declared file and to no other data file`` () =
    withWatchedRepo (fun root ->
        let seen = ResizeArray<FileChangeKind>()
        use watcher = new PollingFileWatcher(root, seen.Add, [], false, None, None)

        for rel, expected in expectations do
            let path = write root rel "edited"
            seen.Clear()
            watcher.Poll()
            test <@ (seen |> Seq.contains (SourceChanged [ path ])) = expected @>)

[<Fact(Timeout = SyncHangBackstopMs)>]
let ``the portable watcher opens a system watcher where each declared file lives`` () =
    withWatchedRepo (fun root ->
        let opened = ResizeArray<FileWatcher.SystemWatcherSpec * (string -> unit)>()
        let seen = ResizeArray<FileChangeKind>()

        let watcher =
            FileWatcher.createPortable root seen.Add [] (fun events spec ->
                opened.Add(spec, events.OnPath)
                new NullStream())

        /// Deliver a write to every system watcher whose directory and filter cover it.
        let deliver (path: string) =
            for spec, handle in List.ofSeq opened do
                let parent = Path.GetDirectoryName path

                let covered =
                    parent = spec.Directory
                    || (spec.IncludeSubdirectories && WatchRouter.isWithin spec.Directory parent)

                if covered && FileWatcher.specAccepts spec path then
                    handle path

        for rel, expected in expectations do
            let path = Path.Combine(root, rel)
            seen.Clear()
            deliver path
            test <@ List.ofSeq seen = (if expected then [ SourceChanged [ path ] ] else []) @>

        // A declaration written while the watcher runs opens one more.
        deliver (write root "tests/P/More.fs" (testsDeclaring """DependsOnFile("late/y.json")"""))
        let late = write root "late/y.json" "original"
        seen.Clear()
        deliver late
        // Its directory did not exist when it was declared, so it waits for the next source edit.
        test <@ seen.Count = 0 @>
        deliver (write root "tests/P/More.fs" (testsDeclaring """DependsOnFile("late/y.json") """))
        seen.Clear()
        deliver late
        test <@ List.ofSeq seen = [ SourceChanged [ late ] ] @>

        (watcher :> IDisposable).Dispose())
