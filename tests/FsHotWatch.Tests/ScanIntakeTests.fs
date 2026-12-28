/// FSHW-209: what a change batch leaves to the scan under way, and what the scan then owes.
module FsHotWatch.Tests.ScanIntakeTests

open System
open Xunit
open Swensen.Unquote
open FsHotWatch.Events
open FsHotWatch.ScanIntake

let private file name = AbsFilePath.create $"/repo/%s{name}.fs"
let private files names = names |> List.map file |> Set.ofList
let private covered = files [ "A"; "B"; "C" ]

let private edit changed dependents : LeftEdit =
    { Changes = [ SourceChanged(changed |> List.map (file >> AbsFilePath.value)) ]
      Changed = files changed
      Dependents = files dependents
      SeenAt = DateTime.UnixEpoch
      LeftAt = DateTime.UnixEpoch }

let private leave (intake: Intake) changed dependents =
    intake.TryLeave(1L, edit changed dependents, ignore)

let private opened () =
    let intake = Intake()
    intake.Open(1L, covered)
    intake

let private closed (intake: Intake) =
    match intake.TryClose() with
    | Closing.Closed settled -> settled
    | Closing.MoreToCheck -> failwith "the intake is still open"

[<Fact>]
let ``an edit is refused, unannounced, with no scan, another model or a file the scan does not cover`` () =
    let announced = ref 0
    let announce () = announced.Value <- announced.Value + 1

    test <@ not (Intake().TryLeave(1L, edit [ "A" ] [], announce)) @>
    test <@ not (opened().TryLeave(2L, edit [ "A" ] [], announce)) @>
    test <@ not (opened().TryLeave(1L, edit [ "A"; "New" ] [], announce)) @>
    test <@ announced.Value = 0 @>

[<Fact>]
let ``a file left before its check starts is checked once, and one left after is taken again`` () =
    let intake = opened ()
    intake.Starting(file "A")
    test <@ leave intake [ "A" ] [ "B"; "Generated" ] @>
    intake.Starting(file "B")
    test <@ intake.TakeToCheck() = files [ "A" ] @>
    test <@ intake.TakeToCheck() = Set.empty @>

[<Fact>]
let ``the intake does not close over a file left since the last look`` () =
    let intake = opened ()
    test <@ leave intake [ "A" ] [] @>
    test <@ intake.TryClose() = Closing.MoreToCheck @>

[<Fact>]
let ``an answer from a check that began before the edit does not count`` () =
    let intake = opened ()
    test <@ leave intake [ "A" ] [ "B" ] @>
    intake.Answered(file "A")
    intake.Starting(file "A")
    intake.Starting(file "B")
    intake.Answered(file "B")
    let settled = closed intake
    test <@ settled.Unanswered = files [ "A" ] @>
    test <@ settled.Answered = files [ "B" ] @>

[<Fact>]
let ``an edit goes back when any file it reaches is unanswered, and an answered one does not`` () =
    let intake = opened ()
    test <@ leave intake [ "A" ] [ "B" ] @>
    test <@ leave intake [ "C" ] [] @>

    for name in [ "A"; "B"; "C" ] do
        intake.Starting(file name)

    intake.Answered(file "A")
    intake.Answered(file "C")
    test <@ (closed intake).GivenBack = files [ "A" ] @>
    // Closed: nothing is owed twice, and the next edit is its own batch's.
    test <@ intake.Abandon().GivenBack = Set.empty @>
    test <@ not (leave intake [ "A" ] []) @>

[<Fact>]
let ``what was left to an attempt a new model replaced is carried to the next, and goes back if that one fails`` () =
    let intake = opened ()
    test <@ leave intake [ "A" ] [] @>
    intake.Open(2L, covered)
    test <@ intake.TakeToCheck() = Set.empty @>
    test <@ intake.Abandon().GivenBack = files [ "A" ] @>
