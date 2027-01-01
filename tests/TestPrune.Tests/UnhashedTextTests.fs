/// Text of a file that no binding, member, case or type header covers: `open`
/// declarations, module-level `do`, pattern `let`s and module attributes
/// (AUTOMATION-1572). Each must be reported when it changes, a use inside one must keep
/// its edge, and a test that reaches it must be selected.
module TestPrune.Tests.UnhashedTextTests

open Xunit
open Swensen.Unquote
open FSharp.Compiler.CodeAnalysis
open TestPrune.AstAnalyzer

let private checker = FSharpChecker.Create()

let private analyzeAt (fileName: string) source =
    let options = getScriptOptions checker fileName source |> Async.RunSynchronously

    match
        analyzeSource checker fileName source options "TestProject"
        |> Async.RunSynchronously
    with
    | Ok r -> r
    | Error msg -> failwith $"Analysis failed: %s{msg}"

let private analyze source =
    analyzeAt "/tmp/UnhashedTextTests.fsx" source

let private changedNames (stored: AnalysisResult) (current: AnalysisResult) =
    TestPrune.SymbolDiff.detectChanges current.Symbols stored.Symbols
    |> fst
    |> TestPrune.SymbolDiff.changedSymbolNames

let private affectedBy (stored: AnalysisResult) (names: string list) =
    let store = TestPrune.InMemoryStore.fromAnalysisResults [ stored ]
    store.QueryAffectedTests names |> List.map _.SymbolFullName |> Set.ofList

/// The tests selected for editing `before` into `after`.
let private selected (before: string) (after: string) =
    let stored = analyze before
    affectedBy stored (changedNames stored (analyze after))

/// A file with one of each form, and a test that reaches module `M.Code`.
let private source (opened: string) (attribute: string) (doBody: string) (pattern: string) (helper: string) : string =
    $"""
module M
type FactAttribute() =
    inherit System.Attribute()
module A =
    let f () = 1
module B =
    let f () = 2
module Inputs =
    let compute () = %s{helper}
    let register () = ()
%s{attribute}
module Code =
    open %s{opened}
    %s{doBody}
    let a, b = %s{pattern}
    let call () = f ()
    let readB () = b
module Apart =
    let alone () = 1
module Tests =
    [<Fact>]
    let callsF () = Code.call () |> ignore
    [<Fact>]
    let readsB () = Code.readB () |> ignore
    [<Fact>]
    let callsAlone () = Apart.alone () |> ignore
"""

let private plain =
    source "A" "[<System.Obsolete \"x\">]" "do Inputs.register ()" "(1, Inputs.compute ())" "1"

[<Fact>]
let ``changing an open declaration selects the tests of its module`` () =
    let after =
        source "B" "[<System.Obsolete \"x\">]" "do Inputs.register ()" "(1, Inputs.compute ())" "1"

    test <@ not (List.isEmpty (changedNames (analyze plain) (analyze after))) @>
    let tests = selected plain after
    test <@ tests.Contains "M.Tests.callsF" @>
    test <@ not (tests.Contains "M.Tests.callsAlone") @>

[<Fact>]
let ``changing a module-level do selects the tests of its module`` () =
    let after =
        source "A" "[<System.Obsolete \"x\">]" "do ignore 3" "(1, Inputs.compute ())" "1"

    let tests = selected plain after
    test <@ tests.Contains "M.Tests.callsF" @>
    test <@ not (tests.Contains "M.Tests.callsAlone") @>

[<Fact>]
let ``changing a module attribute selects the tests of its module`` () =
    let after =
        source "A" "[<System.Obsolete \"y\">]" "do Inputs.register ()" "(1, Inputs.compute ())" "1"

    let tests = selected plain after
    test <@ tests.Contains "M.Tests.callsF" @>
    test <@ not (tests.Contains "M.Tests.callsAlone") @>

[<Fact>]
let ``changing a pattern let selects the readers of each name it binds`` () =
    let after =
        source "A" "[<System.Obsolete \"x\">]" "do Inputs.register ()" "(2, Inputs.compute ())" "1"

    let changed = changedNames (analyze plain) (analyze after)
    test <@ changed |> List.contains "M.Code.a" @>
    test <@ changed |> List.contains "M.Code.b" @>
    test <@ (selected plain after).Contains "M.Tests.readsB" @>

[<Fact>]
let ``a use inside a pattern let reaches the readers of each name it binds`` () =
    // `b` is not the pattern's first name: the edge must not stop at `a`.
    let after =
        source "A" "[<System.Obsolete \"x\">]" "do Inputs.register ()" "(1, Inputs.compute ())" "2"

    test <@ changedNames (analyze plain) (analyze after) = [ "M.Inputs.compute" ] @>
    test <@ (selected plain after).Contains "M.Tests.readsB" @>

[<Fact>]
let ``a use inside a module-level do reaches the tests of its module`` () =
    let tests = affectedBy (analyze plain) [ "M.Inputs.register" ]
    test <@ tests.Contains "M.Tests.callsF" @>
    test <@ not (tests.Contains "M.Tests.callsAlone") @>

[<Theory>]
[<InlineData("let _ = Inputs.register ()")>]
[<InlineData("let () = Inputs.register ()")>]
[<InlineData("Inputs.register ()")>]
let ``a let that binds no name, and a bare expression, are covered as a do is`` (form: string) =
    let withForm =
        source "A" "[<System.Obsolete \"x\">]" form "(1, Inputs.compute ())" "1"

    test <@ (affectedBy (analyze withForm) [ "M.Inputs.register" ]).Contains "M.Tests.callsF" @>

[<Fact>]
let ``a file without an open reports the first one added`` () =
    let without =
        "module M\ntype FactAttribute() =\n    inherit System.Attribute()\n[<Fact>]\nlet t () = ()\n"

    let withOpen = without.Replace("module M\n", "module M\nopen System.IO\n")
    test <@ selected without withOpen = Set.ofList [ "M.t" ] @>

[<Fact>]
let ``a comment or blank line among the opens reports nothing`` () =
    let after = plain.Replace("    open A\n", "\n    // why A\n    open A // here\n")

    test <@ after <> plain @>
    test <@ List.isEmpty (changedNames (analyze plain) (analyze after)) @>

[<Fact>]
let ``adding a function reports that function alone`` () =
    let after = plain.Replace("    let readB", "    let extra () = 5\n    let readB")
    test <@ changedNames (analyze plain) (analyze after) = [ "M.Code.extra" ] @>

[<Fact>]
let ``two files of one namespace do not share their opens`` () =
    let file (opened: string) (typeName: string) =
        $"namespace Shared.Name\nopen %s{opened}\ntype %s{typeName}() =\n    member _.X = 1\n"

    let stored = analyzeAt "/tmp/UnhashedOne.fsx" (file "System" "One")
    let other = analyzeAt "/tmp/UnhashedTwo.fsx" (file "System" "Two")

    let changed =
        changedNames stored (analyzeAt "/tmp/UnhashedOne.fsx" (file "System.IO" "One"))

    test <@ not (List.isEmpty changed) @>

    test
        <@
            other.Symbols
            |> List.forall (fun s -> s.IsExtern || not (List.contains s.FullName changed))
        @>

[<Fact>]
let ``changing an open in a signature file is reported`` () =
    let signature (opened: string) =
        $"module M\nopen %s{opened}\nval f: int -> int\n"

    let analyzeSignature source =
        analyzeAt "/tmp/UnhashedSignature.fsi" source

    test
        <@
            not (
                List.isEmpty (
                    changedNames (analyzeSignature (signature "System")) (analyzeSignature (signature "System.IO"))
                )
            )
        @>

[<Fact>]
let ``opening a module is no dependency on what it opens or on what goes unused in it`` () =
    let file (opened: string) (unused: string) =
        $"""
module M
type FactAttribute() =
    inherit System.Attribute()
module A =
    open %s{opened}
    let used () = 1
    let unused () = %s{unused}
module Code =
    open A
    let call () = 2
module Tests =
    [<Fact>]
    let callsCode () = Code.call () |> ignore
"""

    let before = file "System" "1"
    test <@ Set.isEmpty (selected before (file "System.IO" "1")) @>
    test <@ Set.isEmpty (selected before (file "System" "2")) @>

[<Fact>]
let ``an outer module's open reaches the modules nested in it`` () =
    let file (opened: string) =
        $"""
module M
open %s{opened}
type FactAttribute() =
    inherit System.Attribute()
module Tests =
    [<Fact>]
    let t () = ()
"""

    test <@ (selected (file "System") (file "System.IO")).Contains "M.Tests.t" @>

[<Fact>]
let ``a module-level do reaches the readers of the file's values in every module`` () =
    // Reading `Values.x` runs the file's one static initializer, and with it `Setup`'s `do`.
    let stored =
        analyze
            """
module M
type FactAttribute() =
    inherit System.Attribute()
module Inputs =
    let register () = ()
module Setup =
    do Inputs.register ()
module Values =
    let x = id 1
module Tests =
    [<Fact>]
    let readsX () = Values.x |> ignore
"""

    test <@ (affectedBy stored [ "M.Inputs.register" ]).Contains "M.Tests.readsX" @>

[<Fact>]
let ``a pattern that names its values in a union case or a record binds each of them`` () =
    let file (number: string) =
        $"""
module M
type R = {{ X: int; Y: int }}
let (Some inner) = Some %s{number}
let {{ X = x; Y = y }} = {{ X = 1; Y = %s{number} }}
"""

    let changed = changedNames (analyze (file "1")) (analyze (file "2"))

    for name in [ "M.inner"; "M.x"; "M.y" ] do
        test <@ changed |> List.contains name @>
