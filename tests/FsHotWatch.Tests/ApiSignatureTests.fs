/// The API signature of a file: what the files after it, and the projects that reference
/// its project, can type-check against.
module FsHotWatch.Tests.ApiSignatureTests

open System
open Xunit
open Swensen.Unquote
open FsHotWatch.Events
open FsHotWatch.Tests.TestHelpers

/// A file exercising every kind of declaration a later file can observe.
let private api =
    String.concat
        "\n"
        [ "module Api"
          "open System"
          "type Shape = | Circle of radius: float | Square of side: float"
          "type Point = { X: int; mutable Y: int }"
          "type Box<'a> = { Value: 'a }"
          "type Id = int"
          "type Colour = Red = 1 | Green = 2"
          "exception Boom of string"
          "type internal Hidden = { H: int }"
          "let internal hidden : Hidden = { H = 0 }"
          "type IGreeter = abstract Greet: string -> string"
          "type Greeter(prefix: string) ="
          "    member _.Prefix = prefix"
          "    member internal _.Count = prefix.Length"
          "    member _.Hello(name: string, ?times: int) = prefix + name"
          "    interface IGreeter with"
          "        member _.Greet name = prefix + name"
          "[<Literal>]"
          "let Answer = 42"
          "let mutable counter = 0"
          "[<Obsolete(\"use area\")>]"
          "let size (s: Shape) = match s with Circle r -> r | Square d -> d"
          "let (|Even|_|) (n: int) = if n % 2 = 0 then Some n else None"
          "let equal (a: 'a) (b: 'a) = a = b"
          "let anon : {| A: int; B: string |} = {| A = 1; B = \"b\" |}"
          "let pair : struct (int * string) = struct (1, \"a\")"
          "let dispose (x: 'T when 'T :> System.IDisposable) = x.Dispose()"
          "let asEnum<'T when 'T : enum<int>> (x: 'T) = x"
          "let asDelegate<'T when 'T : delegate<obj * System.EventArgs, unit>> (x: 'T) = x"
          "let describe (n: int) ="
          "    let local = n * 2"
          "    string local"
          "type System.String with"
          "    member s.Shout = s.ToUpperInvariant()"
          "" ]

let private signatureOf (root: string) (source: string) =
    let check = checkAlone root "Api.fs" source

    let errors =
        check.Diagnostics
        |> Array.filter (fun d -> d.Severity = FSharp.Compiler.Diagnostics.FSharpDiagnosticSeverity.Error)

    test <@ Array.isEmpty errors @>
    FsHotWatch.ApiSignature.ofResult None (checkResultOf source (FullCheck(fixtureParse (), check)))

/// `api` with `before` replaced by `after`; the fragment must occur exactly once.
let private edit (source: string) (before: string, after: string) =
    let at = source.IndexOf(before, StringComparison.Ordinal)
    test <@ at >= 0 && source.IndexOf(before, at + 1, StringComparison.Ordinal) < 0 @>
    source.Substring(0, at) + after + source.Substring(at + before.Length)

let private signaturesAcross (source: string) (edits: (string * string) list) =
    withTempDir "api-signature" (fun root ->
        let baseline = signatureOf root source
        test <@ baseline.IsSome @>
        baseline, [ for e in edits -> e, signatureOf root (edit source e) ])

// One real check per edit plus the baseline, each under its own `RealCheckWaitMs`.
[<Fact(Timeout = 21 * RealCheckWaitMs)>]
let ``every declaration change a later file can observe moves the signature`` () =
    let baseline, edited =
        signaturesAcross
            api
            [ "| Square of side: float", "| Square of side: float | Triangle of float"
              "mutable Y: int", "Y: int"
              "type Id = int", "type Id = string"
              "Green = 2", "Green = 3"
              "exception Boom of string", "exception Boom of string * int"
              "type internal Hidden = { H: int }", "type internal Hidden = { H: int64 }\nlet _unused = 0"
              "member internal _.Count = prefix.Length", "member internal _.Count = prefix"
              "?times: int", "?times: int64"
              "let Answer = 42", "let Answer = 43"
              "use area", "use perimeter"
              "let mutable counter = 0", "let counter = 0"
              "then Some n else", "then Some(string n) else"
              "let equal (a: 'a) (b: 'a) = a = b", "let equal (a: 'a) (b: 'a) = obj.ReferenceEquals(a, b)"
              "member s.Shout = s.ToUpperInvariant()", "member s.Shout = s.Length"
              "    member _.Prefix = prefix\n", "    member _.Prefix = prefix\n    member _.Added = 0\n"
              "B: string |} = {| A = 1; B =", "C: string |} = {| A = 1; C ="
              ":> System.IDisposable)", ":> System.IDisposable and 'T : equality)"
              "enum<int>", "enum<int64>"
              "struct (int * string) = struct (1, \"a\")", "int * string = 1, \"a\""
              "System.EventArgs, unit>", "System.EventArgs, int>" ]

    let unchanged =
        edited
        |> List.filter (fun (_, signature) -> signature = baseline)
        |> List.map fst

    test <@ List.isEmpty unchanged @>

// AUTOMATION-1566 (C): where two declarations of a file offer one name, a later file gets the
// LAST one: `fun r -> r.Id + 1` type-checks against `{ Id: int }` and not `{ Id: string }`.
[<Theory(Timeout = 4 * RealCheckWaitMs)>]
[<InlineData("type A = { Id: int }", "type B = { Id: string }")>]
[<InlineData("type A = | Case of int", "type B = | Case of string")>]
[<InlineData("type A = | Case", "[<Literal>]\nlet Case = 1")>]
[<InlineData("let (|Hit|_|) (x: int) = Some x", "let (|Hit|Miss|) (x: string) = if x = \"\" then Miss else Hit")>]
[<InlineData("[<AutoOpen>]\nmodule A =\n    let value = 1", "[<AutoOpen>]\nmodule B =\n    let value = \"\"")>]
let ``swapping two declarations that offer one name moves the signature`` (one: string) (two: string) =
    withTempDir "api-signature-swapped" (fun root ->
        let signature (declarations: string list) =
            signatureOf root (String.concat "\n" ("module M" :: declarations @ [ "" ]))

        let written = signature [ one; two ]
        test <@ written.IsSome @>
        test <@ signature [ two; one ] <> written @>)

[<Fact(Timeout = 4 * RealCheckWaitMs)>]
let ``swapping two members of one type leaves the signature alone, since no later file can tell`` () =
    withTempDir "api-signature-members" (fun root ->
        let signature (members: string list) =
            signatureOf root (String.concat "\n" ("module M" :: "type T() =" :: members @ [ "" ]))

        let written = signature [ "    member _.One = 1"; "    member _.Two = 2" ]
        test <@ written.IsSome @>
        test <@ signature [ "    member _.Two = 2"; "    member _.One = 1" ] = written @>)

// One real check per edit plus the baseline, each under its own `RealCheckWaitMs`.
[<Fact(Timeout = 8 * RealCheckWaitMs)>]
let ``comments, whitespace and bodies leave the signature alone`` () =
    let baseline, edited =
        signaturesAcross
            api
            [ "module Api\n", "module Api\n// every later declaration moves down a line\n\n"
              "Circle r -> r |", "Circle r -> r * 1.0 |"
              "member _.Greet name = prefix + name", "member _.Greet name = name + prefix"
              "let mutable counter = 0", "let mutable counter = 1"
              "    let local = n * 2\n    string local",
              "    let local = n * 3 + 1\n    let other = local\n    string other"
              "let size", "  \nlet size"
              "member _.Hello(name: string, ?times: int) = prefix + name",
              "member _.Hello(name: string, ?times: int) =  name + prefix" ]

    let changed =
        edited
        |> List.filter (fun (_, signature) -> signature <> baseline)
        |> List.map fst

    test <@ List.isEmpty changed @>

[<Fact(Timeout = 4 * RealCheckWaitMs)>]
let ``a file with an inline member has no signature of its own, so its content stands in`` () =
    // An inline member's body is inlined into its callers: a body edit can change what a
    // later file compiles to, so no declaration-only hash may stand for it.
    withTempDir "api-signature-inline" (fun root ->
        let inlined = "module Api\nlet inline twice (x: int) = x + x\n"
        test <@ signatureOf root inlined = None @>
        test <@ signatureOf root (edit inlined ("x + x", "x * 2")) = None @>)

[<Fact(Timeout = 4 * RealCheckWaitMs)>]
let ``a file with errors, or without typed results, has no signature`` () =
    withTempDir "api-signature-errors" (fun root ->
        let broken = "module Api\nlet broken : int = \"text\"\n"
        let check = checkAlone root "Api.fs" broken

        test
            <@ FsHotWatch.ApiSignature.ofResult None (checkResultOf broken (FullCheck(fixtureParse (), check))) = None @>

        test <@ FsHotWatch.ApiSignature.ofResult None (checkResultOf broken (fixtureParseOnly ())) = None @>

        // An FSharpCheckFileResults with no state throws from every query, as FCS can from
        // a symbol property on partially-checked code.
        let stateless =
            System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(
                typeof<FSharp.Compiler.CodeAnalysis.FSharpCheckFileResults>
            )
            :?> FSharp.Compiler.CodeAnalysis.FSharpCheckFileResults

        test
            <@
                FsHotWatch.ApiSignature.ofResult
                    None
                    (checkResultOf "module Api\n" (FullCheck(fixtureParse (), stateless))) = None
            @>)

[<Fact(Timeout = 4 * RealCheckWaitMs)>]
let ``a namespace file has a signature, moved by its types`` () =
    withTempDir "api-signature-namespace" (fun root ->
        let source = "namespace Api.Space\ntype T = { V: int }\n"
        let baseline = signatureOf root source
        test <@ baseline.IsSome @>
        test <@ signatureOf root (edit source ("{ V: int }", "{ V: int64 }")) <> baseline @>)

[<Fact(Timeout = 4 * RealCheckWaitMs)>]
let ``a file with an assembly attribute has no signature of its own`` () =
    // `InternalsVisibleTo` decides what a referencing project may see, and FCS does not
    // report an assembly attribute as a declaration of the file.
    withTempDir "api-signature-assembly" (fun root ->
        let source =
            "namespace Api\n[<assembly: System.Runtime.CompilerServices.InternalsVisibleTo(\"A\")>]\ndo ()\ntype T = { V: int }\n"

        test <@ signatureOf root source = None @>)

/// A downstream file using `api`'s declarations, the way a test project uses its subject.
let private consumer =
    String.concat
        "\n"
        [ "module Consumer"
          "#nowarn \"44\""
          "open Api"
          "let shape = Api.Circle 1.0"
          "let p : Api.Point = { X = 1; Y = 2 }"
          "let b : Api.Box<string> = { Value = \"v\" }"
          "let g = (Api.Greeter \"hi \" :> Api.IGreeter).Greet \"you\""
          "let hello = (Api.Greeter \"hi \").Hello(\"you\")"
          "let a = Api.Answer"
          "let s = Api.size shape"
          "let even = match 4 with Api.Even _ -> 1 | _ -> 0"
          "let same = Api.equal 1 2"
          "let described = Api.describe 3"
          "let shout = \"x\".Shout"
          "" ]

// Two real checks, each under its own `RealCheckWaitMs`.
[<Fact(Timeout = 4 * RealCheckWaitMs)>]
let ``a later file's result standing across an upstream line shift analyses as a fresh one does`` () =
    // An edit that keeps every declaration moves them down the file, and a later file whose
    // check is not repeated keeps a typed tree naming the OLD lines. TestPrune reads those
    // positions (its generic-edge memo keys on them). Its analysis of the standing result
    // must select what its analysis of a fresh check selects, or the cut is unsound for it.
    withTempDir "api-signature-shift" (fun root ->
        let shifted =
            "module Api\n// one\n// two\n\n" + api.Substring("module Api\n".Length)

        let analyse (upSource: string) =
            let result, check = checkDownstream root EarlierFile upSource consumer

            let errors =
                check.Diagnostics
                |> Array.filter (fun d -> d.Severity = FSharp.Compiler.Diagnostics.FSharpDiagnosticSeverity.Error)

            test <@ Array.isEmpty errors @>

            match
                TestPrune.AstAnalyzer.analyzeSourceFromResults
                    "Down.fs"
                    consumer
                    (FileCheckResult.requireParseResults "test" result)
                    check
                    "App"
            with
            | Ok analysis -> analysis
            | Error e -> failwith e

        let standing = analyse api
        let fresh = analyse shifted

        // The edit is one the cut applies to.
        test
            <@
                FsHotWatch.ApiSignature.ofResult
                    None
                    (checkResultOf shifted (FullCheck(fixtureParse (), checkAlone root "Api.fs" shifted))) = FsHotWatch.ApiSignature.ofResult
                    None
                    (checkResultOf api (FullCheck(fixtureParse (), checkAlone root "Api.fs" api)))
            @>

        test <@ not standing.Dependencies.IsEmpty @>
        test <@ standing.Symbols = fresh.Symbols @>
        test <@ standing.Dependencies = fresh.Dependencies @>
        test <@ standing.TestMethods = fresh.TestMethods @>
        test <@ standing.Attributes = fresh.Attributes @>
        test <@ standing.ParentLinks = fresh.ParentLinks @>)

// ADR-059 §17: a filed signature must equal a live one in any later process. FCS
// enumerates an entity's members in an order that is not stable across processes (seen
// on intelligence: a union's compiler-generated `IsX` properties), so the text names them
// in ordinal order, never in the order FCS happened to give.
[<Fact(Timeout = 2 * RealCheckWaitMs)>]
let ``an entity's members are named in ordinal order, never in the order FCS enumerates them`` () =
    withTempDir "api-signature-order" (fun root ->
        let source =
            String.concat
                "\n"
                [ "module Ordered"
                  "type Var = | Zeta | Alpha | Mike | Bravo"
                  "type Thing() ="
                  "    member _.Zulu = 1"
                  "    member _.Alpha = 2"
                  "" ]

        let check = checkAlone root "Ordered.fs" source

        let text =
            (FsHotWatch.ApiSignature.signatureText None (checkResultOf source (FullCheck(fixtureParse (), check))))
                .Value

        // Each entity block: its header line, then its body lines indented by two spaces.
        let blocks =
            text.Split '\n'
            |> Array.fold
                (fun (acc: string list list) line ->
                    if line.StartsWith "  " then
                        match acc with
                        | current :: rest -> (line :: current) :: rest
                        | [] -> [ [ line ] ]
                    else
                        [] :: acc)
                []
            |> List.map List.rev

        let memberLines (block: string list) =
            block |> List.filter (fun line -> line.TrimStart().StartsWith "val ")

        // Positive control: the union's `IsX` members are there to be ordered.
        test
            <@
                blocks
                |> List.exists (fun b -> memberLines b |> List.exists (fun l -> l.Contains "IsAlpha"))
            @>

        for block in blocks do
            let members = memberLines block
            test <@ members = List.sortWith (fun a b -> String.CompareOrdinal(a, b)) members @>)

// A tie in source order: the symbols of one extension property stand at one position, and FCS's
// own order for them is no more stable across processes than that of a type's members.
[<Fact(Timeout = 2 * RealCheckWaitMs)>]
let ``declarations at one position are named in ordinal order`` () =
    withTempDir "api-signature-tie" (fun root ->
        let source =
            String.concat
                "\n"
                [ "module Tied"
                  "type System.Text.StringBuilder with"
                  "    member b.Size with get () = b.Length and set (v: int) = b.Length <- v"
                  "" ]

        let check = checkAlone root "Tied.fs" source

        let text =
            (FsHotWatch.ApiSignature.signatureText None (checkResultOf source (FullCheck(fixtureParse (), check))))
                .Value

        let tied =
            text.Split '\n'
            |> Array.filter (fun line -> line.StartsWith "val ")
            |> List.ofArray

        // Positive control: more than one declaration stands there to be ordered.
        test <@ tied.Length > 1 @>
        test <@ tied = List.sortWith (fun a b -> String.CompareOrdinal(a, b)) tied @>)

/// `source` as `root/Test.fs`, the only file of a test project referencing xUnit, checked
/// through the daemon's checker: the result a `check` record is filed from.
let private checkedTestFileAt (root: string) (source: string) : FileCheckResult =
    System.IO.Directory.CreateDirectory root |> ignore
    let file = System.IO.Path.Combine(root, "Test.fs")
    System.IO.File.WriteAllText(file, source)
    let baseOptions, sdk = sdkProjectOptions.Value

    let options =
        { baseOptions with
            ProjectFileName = System.IO.Path.Combine(root, "Tests.fsproj")
            SourceFiles = [| file |]
            OtherOptions = Array.append sdk [| "-r:" + typeof<FactAttribute>.Assembly.Location |]
            UseScriptResolutionRules = false
            ProjectId = None
            Stamp = None }

    let parse, answer =
        daemonChecker.Value.ParseAndCheckFileInProject(
            file,
            0,
            FSharp.Compiler.Text.SourceText.ofString source,
            options
        )
        |> Async.RunSynchronously

    match answer with
    | FSharp.Compiler.CodeAnalysis.FSharpCheckFileAnswer.Succeeded check ->
        { checkResultOf source (FullCheck(parse, check)) with
            File = AbsFilePath.create file
            ProjectOptions = options }
    | FSharp.Compiler.CodeAnalysis.FSharpCheckFileAnswer.Aborted -> failwith "check aborted"

/// An xUnit v3 test file: `FactAttribute`'s constructor takes `[<CallerFilePath>]` and
/// `[<CallerLineNumber>]`, which FCS fills in with the absolute path and the line. Its
/// literal names the checkout's directory too, the way a fixture path can.
let private xunitTests =
    "module M\n\nopen Xunit\n\n[<Literal>]\nlet Here = __SOURCE_DIRECTORY__ + \"/fixtures\"\n\n[<Fact(Timeout = 60_000)>]\n[<Trait(\"Guard\", \"X\")>]\nlet ``a test`` () = ()\n"

// Two real checks, each under its own `RealCheckWaitMs`.
[<Fact(Timeout = 4 * RealCheckWaitMs)>]
let ``a test file at two checkout roots has one API signature, so later files share their keys`` () =
    // AUTOMATION-1664 (B): the attribute rendered the checkout's own path, so every file
    // after a [<Fact>] file was keyed per checkout.
    withTempDir "api-signature-caller-path" (fun dir ->
        let at name =
            let root = System.IO.Path.Combine(dir, name)
            root, checkedTestFileAt root xunitTests

        let rootOne, one = at "checkout-one"
        let rootTwo, two = at "checkout-two-other-name"

        let filed (root: string) (result: FileCheckResult) =
            (FsHotWatch.CheckRecords.CheckOutputs.ofResult (Some root) result).Value.ApiSignature

        test <@ (filed rootOne one).IsSome @>
        test <@ filed rootOne one = filed rootTwo two @>

        // The control: the literal does carry the checkout's path, and only the root's
        // replacement makes the two agree. The attribute's caller-filled arguments name
        // neither path nor line (B2).
        let text root result =
            (FsHotWatch.ApiSignature.signatureText root result).Value

        test <@ (text (Some rootOne) one).Contains "\"${repo}/fixtures\"" @>
        test <@ not ((text (Some rootOne) one).Contains rootOne) @>
        test <@ text None one <> text None two @>
        test <@ (text (Some rootOne) one).Contains "[<Xunit.FactAttribute (<caller>, <caller>, Timeout = 60000)>]" @>)

// Two real checks, each under its own `RealCheckWaitMs`.
[<Fact(Timeout = 4 * RealCheckWaitMs)>]
let ``a test moved down a line keeps the file's API signature`` () =
    // AUTOMATION-1664 (B2): FactAttribute's `[<CallerLineNumber>]` put the test's line in
    // the signature, so a line added above a test re-keyed every later file of its project.
    withTempDir "api-signature-caller-line" (fun dir ->
        let root = System.IO.Path.Combine(dir, "checkout")

        let signature (source: string) =
            FsHotWatch.ApiSignature.ofResult (Some root) (checkedTestFileAt root source)

        let shifted =
            xunitTests.Replace("open Xunit\n", "open Xunit\n\n// a line added above the test\n")

        test <@ shifted <> xunitTests @>
        test <@ (signature xunitTests).IsSome @>
        test <@ signature shifted = signature xunitTests @>)

[<Fact(Timeout = 2 * RealCheckWaitMs)>]
let ``an attribute declared in the checked project keeps its caller-filled argument, having no metadata to read`` () =
    // FCS reports no caller-info attribute on a parameter, and a type the project declares
    // has no assembly on disk to read one from: its attribute is rendered as FCS formats it.
    withTempDir "api-signature-caller-source" (fun dir ->
        let root = System.IO.Path.Combine(dir, "checkout")

        let source =
            String.concat
                "\n"
                [ "module M"
                  "open System.Runtime.CompilerServices"
                  "open System.Runtime.InteropServices"
                  "type MarkAttribute([<CallerLineNumber; Optional; DefaultParameterValue(0)>] line: int) ="
                  "    inherit System.Attribute()"
                  "    member _.Line = line"
                  ""
                  "[<Mark>]"
                  "let marked () = ()"
                  "" ]

        let text =
            (FsHotWatch.ApiSignature.signatureText (Some root) (checkedTestFileAt root source)).Value

        test <@ text.Contains "[<M.Mark (8)>]" @>)
