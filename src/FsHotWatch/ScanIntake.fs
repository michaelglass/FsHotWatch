/// What change batches leave to the scan under way (FSHW-209).
///
/// An edit sets off a build, and a build rewrites the outputs the checks read, so a batch's
/// checks beside a scan were void once the build ended, and the scan asked again. A scan already
/// waits for the build before each check. So while one is open here, a batch announces its edit,
/// leaves its files and ends. Nothing waits for anything it did not wait for before: a batch
/// never waits for the scan or the build, so the three cannot form a circle.
///
/// No file is left for good. A scan closes only with nothing left to check, and what it could not
/// answer, or left behind by failing, goes back to a change batch.
module internal FsHotWatch.ScanIntake

open System
open System.Threading
open FsHotWatch.Events

/// One change batch's files, left to the scan.
type LeftEdit =
    {
        Changes: FileChangeKind list
        Changed: Set<AbsFilePath>
        /// Every file whose check can read a changed one.
        Dependents: Set<AbsFilePath>
        /// When the watcher reported the batch's first change.
        SeenAt: DateTime
        LeftAt: DateTime
    }

    member this.Files = Set.union this.Changed this.Dependents

/// What a scan that closed owes for the edits left to it.
type Settled =
    {
        Edits: LeftEdit list
        /// Files of those edits the scan published no answer about since they were left.
        Unanswered: Set<AbsFilePath>
    }

    /// The files the scan answered for.
    member this.Answered =
        Set.difference (this.Edits |> Seq.map _.Files |> Set.unionMany) this.Unanswered

    /// The changed files of each edit with an unanswered file: a batch that checks them
    /// finds their dependents itself.
    member this.GivenBack =
        this.Edits
        |> List.filter (fun edit -> not (Set.isEmpty (Set.intersect edit.Files this.Unanswered)))
        |> Seq.map _.Changed
        |> Set.unionMany

[<RequireQualifiedAccess>]
type Closing =
    | Closed of Settled
    /// Files were left since the scan last looked: it is still open.
    | MoreToCheck

type private OpenScan =
    {
        /// The project model the scan captured. A batch of another model leaves nothing here.
        ModelEpoch: int64
        Covers: Set<AbsFilePath>
        Edits: LeftEdit list
        /// Left, and no check of theirs has started since.
        ToCheck: Set<AbsFilePath>
        Unanswered: Set<AbsFilePath>
    }

type private State =
    | NoScan
    | Open of OpenScan

let private nothingLeft: Settled = { Edits = []; Unanswered = Set.empty }

/// The scan's intake. One per daemon, as scans run one at a time. Thread-safe.
type Intake() =
    let gate = Lock()
    let mutable state = NoScan

    let update (change: OpenScan -> OpenScan) =
        Locking.locked gate (fun () ->
            match state with
            | Open scan -> state <- Open(change scan)
            | NoScan -> ())

    /// A scan that has started no check opens, for the files it will check. What was left to
    /// an attempt a new model replaced is carried: this attempt checks every file again.
    member _.Open(modelEpoch: int64, covers: Set<AbsFilePath>) : unit =
        Locking.locked gate (fun () ->
            let edits, unanswered =
                match state with
                | Open replaced -> replaced.Edits, replaced.Unanswered
                | NoScan -> [], Set.empty

            state <-
                Open
                    { ModelEpoch = modelEpoch
                      Covers = covers
                      Edits = edits
                      ToCheck = Set.empty
                      Unanswered = unanswered })

    /// Leave `edit` to the open scan. False, with nothing announced, when no scan of this
    /// model is open or one does not cover a changed file: the batch then checks as it would
    /// alone. `announce` runs before the edit is left and under the same lock, so a check that
    /// starts after it finds the build already owing work.
    member _.TryLeave(modelEpoch: int64, edit: LeftEdit, announce: unit -> unit) : bool =
        Locking.locked gate (fun () ->
            match state with
            | Open scan when scan.ModelEpoch = modelEpoch && Set.isSubset edit.Changed scan.Covers ->
                announce ()
                // A dependent outside the cohort is a generated file, which nobody checks.
                let edit =
                    { edit with
                        Dependents = Set.intersect edit.Dependents scan.Covers }

                state <-
                    Open
                        { scan with
                            Edits = scan.Edits @ [ edit ]
                            ToCheck = Set.union scan.ToCheck edit.Files
                            Unanswered = Set.union scan.Unanswered edit.Files }

                true
            | Open _
            | NoScan -> false)

    /// The scan is about to read `file` for a check it will publish.
    member _.Starting(file: AbsFilePath) : unit =
        update (fun scan ->
            { scan with
                ToCheck = Set.remove file scan.ToCheck })

    /// The scan published an answer about `file`. One whose check began before the file was
    /// last left does not count: the file is still to be checked.
    member _.Answered(file: AbsFilePath) : unit =
        update (fun scan ->
            if Set.contains file scan.ToCheck then
                scan
            else
                { scan with
                    Unanswered = Set.remove file scan.Unanswered })

    /// The files left since their last check started. The caller checks them now.
    member _.TakeToCheck() : Set<AbsFilePath> =
        Locking.locked gate (fun () ->
            match state with
            | Open scan ->
                state <- Open { scan with ToCheck = Set.empty }
                scan.ToCheck
            | NoScan -> Set.empty)

    /// Close, unless files were left since the last `TakeToCheck`.
    member _.TryClose() : Closing =
        Locking.locked gate (fun () ->
            match state with
            | Open scan when not scan.ToCheck.IsEmpty -> Closing.MoreToCheck
            | Open scan ->
                state <- NoScan

                Closing.Closed
                    { Edits = scan.Edits
                      Unanswered = scan.Unanswered }
            | NoScan -> Closing.Closed nothingLeft)

    /// The scan ended, however it did. Nothing is owed after `TryClose` closed it.
    member _.Abandon() : Settled =
        Locking.locked gate (fun () ->
            match state with
            | Open scan ->
                state <- NoScan

                { Edits = scan.Edits
                  Unanswered = scan.Unanswered }
            | NoScan -> nothingLeft)
