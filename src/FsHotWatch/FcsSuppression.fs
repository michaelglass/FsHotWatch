/// Which FCS diagnostics a file's check holds against it.
///
/// The ONE place that decides it. Every reader of a check's diagnostics (the ledger,
/// `Daemon.reportFcsDiagnostics`; TestPrune's cache-poisoning gate, `hasFcsErrors`; and the
/// analysis evidence a receipt is graded from, `AnalysisFileEvidence.fromResult`) goes
/// through here, so no two of them can disagree about a silenced code.
///
/// Only the host's configured codes (`fcsSuppressedCodes`) are applied: an operator's
/// decision, at any severity. A file's own `#nowarn` and `#warnon` are the compiler's to
/// apply, and our FCS does (docs/upstream-fcs.md), so what it reports is held against the file.
///
/// Compiled ahead of `Events` so the evidence there can use it.
module FsHotWatch.FcsSuppression

open FSharp.Compiler.Diagnostics

/// The Error-severity diagnostics in `diagnostics` whose code is not in `suppressedCodes`.
let blockingErrors (suppressedCodes: Set<int>) (diagnostics: FSharpDiagnostic[]) : FSharpDiagnostic[] =
    diagnostics
    |> Array.filter (fun d ->
        d.Severity = FSharpDiagnosticSeverity.Error
        && not (suppressedCodes.Contains d.ErrorNumber))
