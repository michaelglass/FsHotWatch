/// `TestMode` is branched on in exactly one place: `src/FsHotWatch.TestPrune/TestMode.fs`.
///
/// `check` and `confirm` share one run lifecycle, and `confirm` subtracts a named set of
/// work from it (`PassThroughSkip`). A branch on the mode anywhere else is a second path:
/// the next feature added beside it lands on one side and is silently skipped in the
/// other mode. So the rest of `src/` asks the seam a question, and this test refuses any
/// line that names a mode case or compares or matches on a mode itself.
module FsHotWatch.Tests.TestModeSeamTests

open System
open System.IO
open System.Text.RegularExpressions
open Xunit
open Swensen.Unquote
open FsHotWatch.Tests.RepoTasks

/// The seam, repo-relative.
let private seam = "src/FsHotWatch.TestPrune/TestMode.fs"

/// A line of code with its comment removed. A `//` preceded by `:` is a URL, not a
/// comment. Text analysis, and it says so: string literals are not parsed, so a string
/// that spells a mode case is reported too, which is the safe direction.
let private codeOf (line: string) =
    let m = Regex.Match(line, @"(?<!:)//")
    if m.Success then line.Substring(0, m.Index) else line

/// Naming a mode case, or comparing or matching on a `.Mode`.
let private modeBranch =
    Regex(
        @"\b(PassThrough|RecordedOrWhole|ImpactSelection|RequestedOnly|HeldUntilAsked)\b|\.Mode\s*(=|<>)(?!=)|\bmatch\b.*\.Mode\s+with\b"
    )

/// Every line outside the seam that branches on the mode, as `file:line: code`.
let private strayBranches (root: string) =
    FsHotWatch.Tests.TestHelpers.filesUnder FsHotWatch.SafeWalk.SourceExcludedDirs "*.fs" (Path.Combine(root, "src"))
    |> Seq.map (fun path -> Path.GetRelativePath(root, path).Replace('\\', '/'), path)
    |> Seq.filter (fun (relative, _) ->
        relative <> seam
        && not (relative.Contains "/obj/")
        && not (FsHotWatch.Tests.TestHelpers.isTestPruneSource relative))
    |> Seq.collect (fun (relative, path) ->
        File.ReadAllLines path
        |> Seq.mapi (fun i line -> i + 1, line)
        |> Seq.filter (fun (_, line) -> modeBranch.IsMatch(codeOf line))
        |> Seq.map (fun (n, line) -> $"%s{relative}:%d{n}: %s{line.Trim()}"))
    |> List.ofSeq

[<Fact>]
let ``the seam exists and names every mode case`` () =
    // PRESENT, not merely absent: a guard over a renamed or deleted seam would pass by
    // finding nothing to refuse.
    let source = File.ReadAllText(Path.Combine(repoRoot (), seam))

    test
        <@
            source.Contains "| PassThrough"
            && source.Contains "| RecordedOrWhole"
            && source.Contains "| ImpactSelection"
            && source.Contains "| RequestedOnly"
        @>

[<Fact>]
let ``no code outside the seam branches on TestMode`` () =
    let stray = strayBranches (repoRoot ())

    if not (List.isEmpty stray) then
        Assert.Fail(
            "TestMode is branched on outside "
            + seam
            + ". Ask the seam (`TestMode.skips`, `TestMode.requestsFullSuite`) instead, or add \
               the work to `PassThroughSkip` there:\n"
            + String.Join("\n", stray)
        )

[<Theory>]
[<InlineData("        if state.Mode = PassThrough then")>]
[<InlineData("        match inputs.Mode with")>]
[<InlineData("        | ImpactSelection -> ()")>]
[<InlineData("        | RequestedOnly -> ()")>]
[<InlineData("        && flushedState.Mode <> mode")>]
let ``the scan recognises a branch on the mode`` (line: string) =
    test <@ modeBranch.IsMatch(codeOf line) @>

[<Theory>]
[<InlineData("          Mode = state.Mode")>]
[<InlineData("        if TestMode.skips RerunIntents state.Mode then")>]
[<InlineData("        // under PassThrough every arrival attaches")>]
[<InlineData("        let url = \"https://example.invalid\" // PassThrough")>]
let ``the scan leaves questions to the seam alone`` (line: string) =
    test <@ not (modeBranch.IsMatch(codeOf line)) @>

// --- recordsTraces: the one place that decides when a run records traces ---

[<Theory>]
[<InlineData("full-runs", false, true)>]
[<InlineData("every-run", true, true)>]
let ``recordsTraces follows the policy per mode`` (policy: string, underCheck: bool, underConfirm: bool) =
    let p =
        (FsHotWatch.TestPrune.TraceSettings.parseRecording (Some policy) None
         |> Result.toOption
         |> Option.flatten)
            .Value
        |> fst

    test <@ FsHotWatch.TestPrune.TestMode.recordsTraces p FsHotWatch.TestPrune.ImpactSelection = underCheck @>
    test <@ FsHotWatch.TestPrune.TestMode.recordsTraces p FsHotWatch.TestPrune.PassThrough = underConfirm @>

[<Theory>]
[<InlineData("full-runs", "full", true)>]
[<InlineData("full-runs", "", false)>]
[<InlineData("full-runs", "affected", false)>]
[<InlineData("every-run", "full", true)>]
[<InlineData("every-run", "", true)>]
let ``recordsTraces follows the policy per trigger scope`` (policy: string, scope: string, records: bool) =
    // `confirm` sets scope "full"; `check` (and any other scope) runs impact selection.
    let p =
        (FsHotWatch.TestPrune.TraceSettings.parseRecording (Some policy) None
         |> Result.toOption
         |> Option.flatten)
            .Value
        |> fst

    let mode = FsHotWatch.TestPrune.TestMode.ofScope scope
    test <@ FsHotWatch.TestPrune.TestMode.recordsTraces p mode = records @>

[<Fact>]
let ``a daemon session starts recording only under every-run`` () =
    let at policy =
        FsHotWatch.TestPrune.TestMode.recordsTraces policy FsHotWatch.TestPrune.TestMode.initial

    test
        <@
            [ FsHotWatch.TestPrune.RecordFullRuns; FsHotWatch.TestPrune.RecordEveryRun ]
            |> List.map at = [ false; true ]
        @>

// --- afterRun: when a concluded run ends confirm's full-suite scope ---

[<Fact>]
let ``pass-through ends only with a run that executed a project`` () =
    let afterRun = FsHotWatch.TestPrune.TestMode.afterRun
    let passThrough = FsHotWatch.TestPrune.PassThrough
    let impact = FsHotWatch.TestPrune.ImpactSelection
    test <@ afterRun passThrough true passThrough = impact @>
    test <@ afterRun passThrough false passThrough = passThrough @>

[<Fact>]
let ``a run launched under impact selection leaves the current mode alone`` () =
    let afterRun = FsHotWatch.TestPrune.TestMode.afterRun
    let passThrough = FsHotWatch.TestPrune.PassThrough
    let impact = FsHotWatch.TestPrune.ImpactSelection
    // `set-scope full` arrived while a check's run was in flight: that run does not spend it.
    test <@ afterRun impact true passThrough = passThrough @>
    test <@ afterRun impact false impact = impact @>

// --- RequestedOnly: a session that launches only what a command requests ---

[<Theory>]
[<InlineData(true)>]
[<InlineData(false)>]
let ``a session starts in a mode that launches owed runs exactly when asked to`` (launches: bool) =
    let mode = FsHotWatch.TestPrune.TestMode.startingWith launches
    test <@ FsHotWatch.TestPrune.TestMode.launchesOwedRuns mode = launches @>

[<Fact>]
let ``a daemon session starts in check's mode, which launches owed runs`` () =
    test <@ FsHotWatch.TestPrune.TestMode.startingWith true = FsHotWatch.TestPrune.TestMode.initial @>
    test <@ FsHotWatch.TestPrune.TestMode.launchesOwedRuns FsHotWatch.TestPrune.PassThrough @>

[<Fact>]
let ``a requested-only session skips nothing, records no full-run traces, and outlives its runs`` () =
    let requestedOnly = FsHotWatch.TestPrune.TestMode.startingWith false
    test <@ FsHotWatch.TestPrune.TestMode.skipped requestedOnly = Set.empty @>
    test <@ not (FsHotWatch.TestPrune.TestMode.requestsFullSuite requestedOnly) @>
    test <@ not (FsHotWatch.TestPrune.TestMode.recordsTraces FsHotWatch.TestPrune.RecordFullRuns requestedOnly) @>
    test <@ FsHotWatch.TestPrune.TestMode.afterRun requestedOnly true requestedOnly = requestedOnly @>
    // `set-scope` names only `check`'s and `confirm`'s modes: no request reaches this one.
    test <@ FsHotWatch.TestPrune.TestMode.launchesOwedRuns (FsHotWatch.TestPrune.TestMode.ofScope "requested-only") @>

// --- runOn "request": a daemon that launches only the runs a command asks for ---

[<Fact>]
let ``an owed-run request arms a requested-only session and leaves check's and confirm's modes alone`` () =
    let arm = FsHotWatch.TestPrune.TestMode.armOwedRun
    let requestedOnly = FsHotWatch.TestPrune.TestMode.startingWith false
    let impact = FsHotWatch.TestPrune.ImpactSelection
    let passThrough = FsHotWatch.TestPrune.PassThrough
    test <@ arm requestedOnly = impact @>
    test <@ arm impact = impact @>
    // A confirm's pending full-suite scope is not narrowed by a check asking for its run.
    test <@ arm passThrough = passThrough @>

[<Fact>]
let ``a run that executed returns a requested-only session to holding`` () =
    let afterRunIn = FsHotWatch.TestPrune.TestMode.afterRunIn
    let home = FsHotWatch.TestPrune.TestMode.startingWith false
    let impact = FsHotWatch.TestPrune.ImpactSelection
    let passThrough = FsHotWatch.TestPrune.PassThrough
    test <@ afterRunIn home impact true impact = home @>
    test <@ afterRunIn home passThrough true passThrough = home @>
    // A run that executed nothing has not run what was asked: the request stands.
    test <@ afterRunIn home impact false impact = impact @>
    test <@ afterRunIn home passThrough false passThrough = passThrough @>
    // `set-scope full` arrived while the check's run was in flight: that run does not spend it.
    test <@ afterRunIn home impact true passThrough = passThrough @>

[<Fact>]
let ``a run that executed ends a hold that lasts until asked, and a requested run does not`` () =
    let afterRunIn = FsHotWatch.TestPrune.TestMode.afterRunIn
    let held = FsHotWatch.TestPrune.TestMode.heldUntilAsked
    let impact = FsHotWatch.TestPrune.ImpactSelection
    let passThrough = FsHotWatch.TestPrune.PassThrough
    test <@ not (FsHotWatch.TestPrune.TestMode.launchesOwedRuns held) @>
    test <@ FsHotWatch.TestPrune.TestMode.armOwedRun held = impact @>
    test <@ afterRunIn held held true held = held @>
    test <@ afterRunIn held impact true impact = impact @>
    test <@ afterRunIn held passThrough true passThrough = impact @>
    test <@ afterRunIn held passThrough false passThrough = passThrough @>

[<Fact>]
let ``afterRun is afterRunIn a daemon's starting mode`` () =
    let initial = FsHotWatch.TestPrune.TestMode.initial

    for launched in [ FsHotWatch.TestPrune.ImpactSelection; FsHotWatch.TestPrune.PassThrough ] do
        for current in [ FsHotWatch.TestPrune.ImpactSelection; FsHotWatch.TestPrune.PassThrough ] do
            for executed in [ true; false ] do
                test
                    <@
                        FsHotWatch.TestPrune.TestMode.afterRun launched executed current = FsHotWatch.TestPrune.TestMode.afterRunIn
                            initial
                            launched
                            executed
                            current
                    @>
