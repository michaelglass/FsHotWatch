module FsHotWatch.Plugin

/// A function that handles a named command with string arguments and returns a result.
type CommandHandler = string array -> Async<string>

/// What a plugin command's reply is, as the plugin declares it. A client renders a reply by
/// its schema, never by which fields its payload happens to have.
[<RequireQualifiedAccess>]
type ReplySchema =
    /// A versioned schema the plugin owns, such as `build/build-status-v1`. Changing what the
    /// reply holds changes the id.
    | Typed of id: string
    /// Free-form output with no schema, and why: a reply that passes another tool's text
    /// through, or a command that declares none.
    | Raw of reason: string

module ReplySchema =
    /// What a command that declares no reply schema answers with.
    let undeclared = ReplySchema.Raw "the command declares no reply schema"

/// What one preprocessor pass did — as evidence, not as a count.
///
/// `Modified` alone (the old return value) could not tell "every file was already clean"
/// from "no formatter ran at all": a pass that never consulted its tool also rewrote
/// nothing, and the daemon rendered both as `formatted 0 files`. So a
/// pass now says what it examined and what ran, and a pass that could not run at all is
/// an `Error` rather than an empty list.
type PreprocessResult =
    {
        /// Files whose bytes this pass rewrote. The daemon records their new content as
        /// seen, so the watcher's echo of the write is no change.
        Modified: string list
        /// Files the pass actually examined, after its own filters (extension, ignore
        /// files). `0` with a non-empty batch means the batch held nothing for this pass.
        Considered: int
        /// Files the pass examined but its tool could not process (a file the formatter
        /// cannot parse), each with the tool's reason. A non-empty list FAILS the pass: the
        /// host records a Failed status naming every file, while still suppressing the
        /// watcher echo of what it did rewrite. Never dropped into a log line, because a
        /// pass that refused a file has not established that the file is formatted.
        Failures: (string * string) list
        /// What ran, for the status line — a formatter's binary and version, pinned where.
        Evidence: string
    }

/// A preprocessor runs before events are dispatched to plugins.
/// Use for format-on-save: the preprocessor may rewrite files,
/// and the daemon does not check again for its own writes.
type IFsHotWatchPreprocessor =
    abstract Name: string
    /// Process changed files before they're dispatched. `Ok` carries the files that
    /// were modified (so the daemon can record their content as seen) and the evidence of what
    /// ran; `Error reason` means the pass could not run at all — its tool is not pinned
    /// or not restored — and NO file was examined. The host reports that as a failure,
    /// never as "none rewritten". `changedFiles` holds only the repository's own files
    /// (`RepoFiles.RepoFile`): the host parses every batch at its boundary, so a file outside
    /// the root, behind a link out of it, ignored, or build output is never offered.
    abstract Process: changedFiles: RepoFiles.RepoFile list -> repoRoot: string -> Result<PreprocessResult, string>
    abstract Dispose: unit -> unit
