/// `mise run land-main` (scripts/land-main.sh) lands FsHotWatch by hand (FSHW-185): inside the
/// slot it merges main, gates the merge, and says whether the commit may be pushed.
///
/// Each test runs the script on a real jj repository with a real origin. The gate and `heavy-run`
/// are fakes, so what is pinned is the script's contract, not land-check's or heavy-run's.
module FsHotWatch.Tests.LandMainTests

open System
open System.Diagnostics
open System.IO
open Xunit
open Swensen.Unquote
open FsHotWatch.Tests.RealTools
open FsHotWatch.Tests.RepoTasks
open FsHotWatch.Tests.TestHelpers

/// How long one run of the script may take: each takes seconds, the rest is for a loaded machine.
let private scriptLimitMs = 120000

/// The status `heavy-run --status --json` prints with these labels holding the slot and queued.
let private status (holding: string list) (queued: string list) =
    let jobs labels =
        labels
        |> List.map (fun label -> "{\"pid\":7,\"label\":\"" + label + "\"}")
        |> String.concat ","

    $"""{{"slot":{{"Held":{{"process_table":"Read","holders":[%s{jobs holding}]}}}},"queued":[%s{jobs queued}]}}"""

let private mergeQueue = "factory-merge-queue FSHW project 5"
let private handLand = "land-main FSHW"

/// A directory holding `origin` (main's checkout), `work` (the lander's clone), a home and fakes.
type private Land =
    { Dir: string }

    member this.Work = Path.Combine(this.Dir, "work")
    member this.Origin = Path.Combine(this.Dir, "origin")
    member this.Home = Path.Combine(this.Dir, "home")
    member this.Bin = Path.Combine(this.Dir, "bin")
    /// The replies of the fake heavy-run: `status-1`, `status-2`…, the last one repeated.
    member this.Status n = Path.Combine(this.Dir, $"status-%d{n}")

    member this.Statuses(replies: string list) =
        replies
        |> List.iteri (fun i reply -> File.WriteAllText(this.Status(i + 1), reply))

    /// Make this machine the factory machine `number`.
    member this.Machine(number: int) =
        let state = Path.Combine(this.Home, ".local", "state", "factory", "sched-x")
        Directory.CreateDirectory state |> ignore
        File.WriteAllText(Path.Combine(state, "scheduler.json"), "{\"machine\": " + string number + "}")

/// A shell command that commits `text` to `file` on origin's main.
let private commitOnMain (site: Land) (file: string) (text: string) =
    $"cd '%s{site.Origin}' && echo \"%s{text}\" > %s{file} && git add . && "
    + "git -c user.name=t -c user.email=t@example.com -c commit.gpgsign=false commit -qm 'main moves'"

let private sh (site: Land) (command: string) = run site.Dir "bash" [ "-c"; command ]

/// A clone whose work is one described commit on main, on machine 2 with only this land in the slot.
let private withLand (name: string) (body: Land -> unit) =
    requireTools [ "jj"; "git"; "jq" ]

    withTempDir name (fun dir ->
        let site = { Dir = dir }

        for d in [ site.Origin; site.Home; site.Bin ] do
            Directory.CreateDirectory d |> ignore

        run site.Origin "git" [ "init"; "-q"; "-b"; "main" ]
        sh site (commitOnMain site "shared" "base")
        run dir "jj" [ "git"; "clone"; site.Origin; site.Work ]
        File.WriteAllText(Path.Combine(site.Work, "mine"), "mine\n")
        run site.Work "jj" [ "describe"; "-m"; "my change" ]

        site.Machine 2
        site.Statuses [ status [ handLand ] [] ]

        let heavyRun = Path.Combine(site.Bin, "heavy-run")

        File.WriteAllText(
            heavyRun,
            $"""#!/usr/bin/env bash
cd '%s{dir}' || exit 9
echo x >> asked
n=$(($(wc -l < asked)))
while [ ! -f "status-$n" ]; do n=$((n - 1)); done
cat "status-$n"
"""
        )

        run dir "chmod" [ "+x"; heavyRun ]
        body site)

/// Run the script in the work with `gate`; `held` says whether heavy-run gave it the slot.
let private landWith (held: bool) (site: Land) (gate: string) =
    let start =
        ProcessStartInfo("bash", [ Path.Combine(repoRoot (), "scripts", "land-main.sh"); gate ])

    start.WorkingDirectory <- site.Work
    start.RedirectStandardOutput <- true
    start.RedirectStandardError <- true
    let path = Environment.GetEnvironmentVariable "PATH"

    for name, value in
        [ "PATH", $"%s{site.Bin}:%s{path}"
          "HOME", site.Home
          "GIT_CONFIG_GLOBAL", "/dev/null"
          "JJ_CONFIG", "/dev/null"
          "JJ_USER", "t"
          "JJ_EMAIL", "t@example.com"
          "LAND_MAIN_POLL_SECONDS", "0"
          "LAND_MAIN_SETTLE_SECONDS", "0" ] do
        start.Environment[name] <- value

    start.Environment.Remove "HEAVY_RUN_HELD" |> ignore

    if held then
        start.Environment["HEAVY_RUN_HELD"] <- "1"

    use script = Process.Start start
    let stdout = script.StandardOutput.ReadToEndAsync()
    let stderr = script.StandardError.ReadToEndAsync()

    if not (script.WaitForExit scriptLimitMs) then
        script.Kill true
        failwith "land-main.sh did not end within its time limit"

    script.ExitCode, stdout.Result + stderr.Result

let private landMain site gate = landWith true site gate

/// A gate that counts its runs in `gates` beside the work, then runs `rest`.
let private gateThen (site: Land) (rest: string) =
    $"echo run >> '%s{site.Dir}/gates'; %s{rest}"

let private gates (site: Land) =
    let log = Path.Combine(site.Dir, "gates")
    if File.Exists log then File.ReadAllLines(log).Length else 0

/// The commit the script says to push, if it says so.
let private toPush (output: string) =
    output.Split('\n')
    |> Array.tryPick (fun line ->
        match line.Split("land-main: push now: ") with
        | [| ""; commit |] -> Some commit
        | _ -> None)

[<Fact>]
let ``main is merged into the work, the merge is gated, and its commit is the one to push`` () =
    withLand "land-main-merges" (fun site ->
        sh site (commitOnMain site "other" "theirs")

        // The gate sees both sides.
        let code, output = landMain site (gateThen site "test -f mine && test -f other")

        test <@ code = 0 @>
        test <@ gates site = 1 @>
        let commit = toPush output
        test <@ commit.IsSome @>
        // It is a fast-forward of origin's main.
        run site.Work "jj" [ "git"; "export" ]
        run site.Work "jj" [ "bookmark"; "set"; "main"; "-r"; commit.Value ]
        run site.Origin "git" [ "checkout"; "-q"; "--detach" ]
        run site.Work "jj" [ "git"; "push"; "--remote"; "origin"; "-b"; "main" ])

[<Fact>]
let ``a conflict with main stops the land before the gate and names the file`` () =
    withLand "land-main-conflict" (fun site ->
        File.WriteAllText(Path.Combine(site.Work, "shared"), "mine\n")
        sh site (commitOnMain site "shared" "theirs")

        let code, output = landMain site (gateThen site "true")

        test <@ code = 3 @>
        test <@ gates site = 0 @>
        test <@ output.Contains "shared" @>
        test <@ (toPush output).IsNone @>)

[<Fact>]
let ``a red gate names no commit to push`` () =
    withLand "land-main-red" (fun site ->
        let code, output = landMain site "exit 7"

        test <@ code = 1 @>
        test <@ output.Contains "exit 7" @>
        test <@ (toPush output).IsNone @>)

[<Fact>]
let ``a gate that changes a file has not judged the commit, so there is none to push`` () =
    withLand "land-main-gate-writes" (fun site ->
        let code, output = landMain site "echo formatted > mine"

        test <@ code = 1 @>
        test <@ (toPush output).IsNone @>)

[<Fact>]
let ``a main that moves during the gate is merged and gated again in the same turn`` () =
    withLand "land-main-moved" (fun site ->
        let move = commitOnMain site "late" "late"
        let moveOnce = $"[ $(wc -l < '%s{site.Dir}/gates') -gt 1 ] || (%s{move})"

        let code, output = landMain site (gateThen site moveOnce)

        test <@ code = 0 @>
        test <@ gates site = 2 @>
        test <@ File.Exists(Path.Combine(site.Work, "late")) @>
        test <@ (toPush output).IsSome @>)

[<Fact>]
let ``a main that moves during every gate ends in do not push`` () =
    withLand "land-main-restless" (fun site ->
        let move = commitOnMain site "late" "$RANDOM$RANDOM"
        let code, output = landMain site (gateThen site move)

        test <@ code = 4 @>
        test <@ gates site = 3 @>
        test <@ output.Contains "DO NOT PUSH" @>
        test <@ (toPush output).IsNone @>)

[<Fact>]
let ``a running merge queue check is waited for before the commit is named`` () =
    withLand "land-main-queue" (fun site ->
        // Idle before the merge, then running for two looks, then gone.
        let running = status [ handLand; mergeQueue ] []
        let idle = status [ handLand ] []
        site.Statuses [ idle; running; running; idle ]

        let code, output = landMain site (gateThen site "true")

        test <@ code = 0 @>
        test <@ output.Contains $"waiting for a running merge queue check: %s{mergeQueue}" @>
        test <@ (toPush output).IsSome @>)

[<Fact>]
let ``another project's merge queue is not waited for, and a queued check is named`` () =
    withLand "land-main-other-queue" (fun site ->
        site.Statuses [ status [ handLand; "factory-merge-queue FAC project 1" ] [ mergeQueue ] ]

        let code, output = landMain site "true"

        test <@ code = 0 @>
        test <@ not (output.Contains "waiting for") @>
        test <@ output.Contains $"queued merge queue check may have to run again after this push: %s{mergeQueue}" @>)

/// Ways the merge queue cannot be read; none may come out as "push now".
[<Theory>]
[<InlineData(4, "")>]
[<InlineData(2, "not json")>]
[<InlineData(2, """{"slot":"Renamed","queued":[]}""")>]
[<InlineData(2, """{"slot":{"Held":{"process_table":{"Unread":"ps failed"},"holders":[]}},"queued":[]}""")>]
let ``a merge queue that cannot be read is said to be unknown, and no push is advised`` (machine: int, reply: string) =
    withLand "land-main-unknown" (fun site ->
        site.Machine machine
        site.Statuses [ (if reply = "" then status [ handLand ] [] else reply) ]

        let code, output = landMain site "true"

        test <@ code = 5 @>
        test <@ output.Contains "CANNOT TELL" @>
        test <@ (toPush output).IsNone @>)

[<Fact>]
let ``outside the slot it refuses before it merges, naming the heavy-run command`` () =
    withLand "land-main-no-slot" (fun site ->
        let code, output = landWith false site (gateThen site "true")

        test <@ code = 2 @>
        test <@ gates site = 0 @>
        test <@ output.Contains "heavy-run \"land-main FSHW\" -- mise run land-main" @>)

[<Fact>]
let ``the task gates with land-check, and nothing runs before the merge`` () =
    let mise = miseToml (repoRoot ())

    test <@ (commandLines mise "land-main").Contains "run = \"bash scripts/land-main.sh 'mise run land-check'\"" @>
    // A `depends` entry would run on the tree before main is merged into it.
    test <@ List.isEmpty (dependsOf mise "land-main") @>
