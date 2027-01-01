/// File inputs reached through the BCL overloads the original shim set left out: one
/// call per family, so a woven run shows whether each family is recorded.
module FxLib.InputReads

open System
open System.IO

/// A `DirectoryInfo` listing of directories.
let directoryInfoDirectories (dir: string) =
    DirectoryInfo(dir).GetDirectories().Length

/// A listing that takes `EnumerationOptions`.
let listingWithOptions (dir: string) =
    Directory.GetFiles(dir, "*", EnumerationOptions()).Length

/// A `StreamReader` opened by path with the encoding-detection flag.
let readerWithDetection (path: string) =
    use reader = new StreamReader(path, true)
    reader.ReadToEnd().Length

/// A file's metadata through `File`'s static readers.
let fileMetadata (path: string) =
    File.GetLastWriteTimeUtc(path).Ticks + int64 (File.GetAttributes path)

/// A file's length, a `FileInfo` getter.
let fileLength (path: string) = FileInfo(path).Length

/// A file's write time through the getter `FileInfo` inherits from `FileSystemInfo`.
let fileInfoWriteTime (path: string) = FileInfo(path).LastWriteTimeUtc.Ticks

/// A directory's write time through `Directory`.
let directoryWriteTime (dir: string) =
    Directory.GetLastWriteTimeUtc(dir).Ticks

let fileExists (path: string) = File.Exists path

let directoryExists (path: string) = Directory.Exists path

/// Whether anything is at `path`, through the probe that takes a file or a directory.
let pathExists (path: string) = Path.Exists path

/// A file's content, read by copying it somewhere else.
let copiedText (source: string) (destination: string) =
    File.Copy(source, destination)
    File.ReadAllText destination

/// A file's content, read by `FileInfo`'s copy.
let copiedToText (source: string) (destination: string) =
    FileInfo(source).CopyTo(destination, true) |> ignore
    File.ReadAllText destination

let environmentVariable (name: string) =
    Environment.GetEnvironmentVariable name |> Option.ofObj

/// The process's whole environment.
let environmentCount () =
    Environment.GetEnvironmentVariables().Count
