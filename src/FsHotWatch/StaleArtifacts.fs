/// Build outputs that do not reflect what they were built from: the build plugin finds
/// them, the shared "build-artifacts" lease carries them to the next launch, and every
/// refusal is phrased here.
module FsHotWatch.StaleArtifacts

open System
open System.IO

/// A file and when it was last written (UTC), as read when the finding was made.
type StampedFile = { Path: string; WrittenAt: DateTime }

module StampedFile =
    let read (path: string) : StampedFile =
        { Path = path
          WrittenAt = File.GetLastWriteTimeUtc path }

    /// Milliseconds, because an output and the input that outran it are often written in
    /// the same second.
    let describe (file: StampedFile) : string =
        if Interruption.wasLeftIncomplete file.WrittenAt then
            $"%s{file.Path} (possibly left incomplete when a daemon was stopped)"
        else
            let writtenAt = file.WrittenAt.ToString "yyyy-MM-ddTHH:mm:ss.fff"
            $"%s{file.Path} (%s{writtenAt}Z)"

/// Why a project's build output is stale after a build that reported success.
type StaleReason =
    | DllMissing of dllPath: string
    | DllOlderThanSource of dll: StampedFile * newestSource: StampedFile
    /// A dependency assembly the build is responsible for copying into a consumer
    /// project's output directory matches NO output of the producing project on size
    /// AND mtime — which is precisely MSBuild's own `SkipUnchangedFiles` predicate, so
    /// the next real build will re-emit it and a stored `built N projects` that never
    /// ran is a claim about work still outstanding.
    ///
    /// The class the stale-copy wedge is actually made of, and the one the plugin
    /// could not see: the compile checks above ask about a project's OWN assembly, and
    /// a working-copy flip refreshes `src/**` outputs while every test project's COPY of
    /// them is left behind. `otherOrigins` are the producer's outputs for its other target
    /// frameworks, any of which the copy may rightly hold.
    | CopyPendingFromOrigin of origin: StampedFile * otherOrigins: string list * copy: StampedFile
    /// A project's published reference assembly (`obj/<cfg>/<tfm>/ref/X.dll`, what its
    /// dependents compile against) holds other bytes than the one the compiler last wrote
    /// (`refint/X.dll`): `CopyRefAssembly` skipped the copy because the MVIDs matched, which
    /// the F# compiler's signature hash allows across a real API change
    /// (`RefAssemblyFreshness`). Every dependent compiled since was checked against an
    /// API that no longer exists.
    | RefAssemblyStale of intermediate: StampedFile * published: StampedFile

type StaleArtifact =
    { Project: string; Reason: StaleReason }

/// One line naming the artifact, when it was built, and the newer input behind the finding.
let describe (stale: StaleArtifact) : string =
    let stamped = StampedFile.describe

    match stale.Reason with
    | DllMissing path -> $"%s{stale.Project}: %s{path} was never built"
    | DllOlderThanSource(dll, source) ->
        $"%s{stale.Project}: %s{stamped dll} is older than its source %s{stamped source}"
    | CopyPendingFromOrigin(origin, _, copy) ->
        $"%s{stale.Project}: %s{stamped copy} is not a copy of %s{stamped origin} — the build still owes that copy"
    | RefAssemblyStale(intermediate, published) ->
        $"%s{stale.Project}: the reference assembly dependents compile against, %s{stamped published}, is not the \
          one the compiler wrote, %s{stamped intermediate}"

/// Every finding, one per line.
let describeAll (stale: StaleArtifact list) : string =
    stale |> List.map describe |> String.concat "\n"

/// Is the finding still true of the files on disk now?
///
/// A finding is made when a build ends, but a compile run outside fshw can settle it
/// without fshw building again. A file that cannot be read settles nothing.
let isStillStale (stale: StaleArtifact) : bool =
    let holdsBytesOfAny (origins: string list) (copy: string) =
        let copyHash = ContentHash.ofFile copy

        ContentHash.isReadable copyHash
        && origins |> List.exists (fun origin -> ContentHash.ofFile origin = copyHash)

    match stale.Reason with
    | DllMissing path -> not (File.Exists path)
    | DllOlderThanSource(dll, source) ->
        // A source deleted since reads as written in 1601, so it makes nothing stale.
        not (File.Exists dll.Path)
        || File.GetLastWriteTimeUtc dll.Path < File.GetLastWriteTimeUtc source.Path
    | CopyPendingFromOrigin(origin, otherOrigins, copy) -> not (holdsBytesOfAny (origin.Path :: otherOrigins) copy.Path)
    | RefAssemblyStale(intermediate, published) -> not (holdsBytesOfAny [ intermediate.Path ] published.Path)
