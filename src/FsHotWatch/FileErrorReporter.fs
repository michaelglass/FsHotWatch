module FsHotWatch.FileErrorReporter

open System.IO
open System.Text.Json
open FsHotWatch.ErrorLedger

let private sanitizeFileName = FsHotWatch.StringHelpers.sanitizeFileName

/// The file in the errors directory that holds what `plugin` reported against `file`.
let errorFileName (plugin: string) (file: string) =
    $"%s{plugin}--%s{sanitizeFileName file}.json"

let private jsonOptions = JsonSerializerOptions(WriteIndented = true)

/// The per-field cap, re-exported from `ErrorLedger.Transport` — where it moved so the
/// IPC mirror is bound by the SAME number rather than by nothing at all.
/// Kept as a name here because this file's own readers and tests ask
/// "what does the on-disk ledger cap a field at?" and the answer must not require
/// knowing which module owns it.
let maxFieldChars = ErrorLedger.Transport.MaxFieldChars

let internal truncateField (s: string) : string = ErrorLedger.Transport.truncateField s

let private tryDelete path = File.Delete(path)

/// Writes per-plugin per-file JSON error files to a directory.
type FileErrorReporter(errorDir: string) =
    do Directory.CreateDirectory(errorDir) |> ignore

    let serializeEntries (entries: ErrorEntry list) =
        let records =
            entries
            |> List.map (fun e ->
                {| message = truncateField e.Message
                   severity = DiagnosticSeverity.toString e.Severity
                   line = e.Line
                   column = e.Column
                   detail = e.Detail |> Option.map truncateField |})

        JsonSerializer.Serialize(records, jsonOptions)

    let writePath plugin file =
        Path.Combine(errorDir, errorFileName plugin file)

    interface IErrorReporter with
        member _.Report plugin file entries =
            let path = writePath plugin file

            if entries.IsEmpty then
                tryDelete path
            else
                File.WriteAllText(path, serializeEntries entries)

        member _.Clear plugin file = tryDelete (writePath plugin file)

        member _.ClearPlugin plugin =
            let prefix = $"%s{plugin}--"

            for f in Directory.EnumerateFiles(errorDir, "*.json") do
                if Path.GetFileName(f).StartsWith(prefix) then
                    File.Delete(f)

        member _.ClearAll() =
            for f in Directory.EnumerateFiles(errorDir, "*.json") do
                File.Delete(f)
