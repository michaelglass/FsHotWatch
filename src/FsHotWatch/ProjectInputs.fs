/// The files a project's build reads that are neither its compile items nor other projects:
/// the MSBuild files it imports, explicitly and implicitly, and the files its items name
/// (`EmbeddedResource`, `Content`, `None` and any other kind).
///
/// Read from the XML, not from an MSBuild evaluation: the build's cache key asks at every
/// lookup, and evaluating each project there would cost more than the lookup saves. So this
/// answers generously. A condition is taken to hold either way, an `Exclude` is ignored, and
/// a path with a property nobody here defines is looked for above the file that names it. A
/// file named needlessly costs one build; a file missed replays a build that never read it.
module FsHotWatch.ProjectInputs

open System
open System.IO
open System.Text.RegularExpressions
open System.Xml.Linq

/// What the MSBuild files read so far say, in the order MSBuild reads them.
type private Read =
    {
        /// The files read, each once.
        Files: Set<string>
        /// The values each property may have, by upper-cased name (MSBuild ignores case).
        Properties: Map<string, string list>
        /// What the items name, unexpanded, with the file that names each: an item sees every
        /// property, one defined after it included.
        Items: (string * string) list
        /// The SDKs named.
        Sdks: Set<string>
    }

let private propertyReference =
    Regex(@"\$\(([A-Za-z_][\w\-]*)\)", RegexOptions.Compiled)

let private attribute (name: string) (element: XElement) =
    element.Attribute(XName.Get name)
    |> Option.ofObj
    |> Option.map _.Value
    |> Option.filter (fun value -> value.Trim() <> "")

/// `properties` with those MSBuild itself gives `file` while it builds `project`.
let private inFile (project: string) (file: string) (properties: Map<string, string list>) : Map<string, string list> =
    let fileDirectory, projectDirectory =
        Path.GetDirectoryName file, Path.GetDirectoryName project

    properties
    |> Map.add "MSBUILDTHISFILEDIRECTORY" [ fileDirectory + "/" ]
    |> Map.add "MSBUILDPROJECTDIRECTORY" [ projectDirectory ]
    |> Map.add "PROJECTDIR" [ projectDirectory + "/" ]
    |> Map.add "MSBUILDPROJECTNAME" [ Path.GetFileNameWithoutExtension project ]

/// Every text `text` can be once the properties it mentions have their values. A property with
/// no known value stays as written. It ends: no value holds a reference to a property.
let rec private expand (properties: Map<string, string list>) (text: string) : string list =
    propertyReference.Matches text
    |> Seq.tryPick (fun reference ->
        properties
        |> Map.tryFind (reference.Groups[1].Value.ToUpperInvariant())
        |> Option.map (fun values -> reference, values))
    |> function
        | None -> [ text ]
        | Some(reference, values) ->
            values
            |> List.collect (fun value ->
                expand properties (text.Remove(reference.Index, reference.Length).Insert(reference.Index, value)))
            |> List.distinct

let private isWildcard (path: string) = path.IndexOfAny [| '*'; '?' |] >= 0

/// The existing files `path` names; it is absolute and may hold wildcards. Build output is not
/// walked. A wildcard above the last segment matches at any depth.
let private filesAt (path: string) : string list =
    let path = path.Replace('\\', '/')

    match path.IndexOfAny [| '*'; '?' |] with
    | -1 -> if File.Exists path then [ path ] else []
    | wildcard ->
        let root = path.Substring(0, path.LastIndexOf('/', wildcard) + 1)
        let name = path.Substring(path.LastIndexOf '/' + 1)
        let pattern = if name = "**" then "*" else name

        if root.Length + name.Length = path.Length && name <> "**" then
            SafeWalk.filesIn root pattern |> Result.defaultValue [||] |> List.ofArray
        else
            // A directory the walk cannot enter is one the build cannot read either.
            (SafeWalk.walk SafeWalk.SourceExcludedDirs pattern root).Files
            |> List.map _.FullName

let rec private directoriesUp (directory: string) : string list =
    match Path.GetDirectoryName directory with
    | null -> [ directory ]
    | parent -> directory :: directoriesUp parent

/// The existing files that `text`, its known properties expanded, may name from `directory`.
///
/// What is left unexpanded is a property defined elsewhere (`$(RepoRoot)build/x.props`) or an
/// MSBuild function (`GetPathOfFileAbove`, `GetDirectoryNameOfFileAbove`). Both name a place at
/// or above the file in nearly every repository, so the literal rest of the path, or else the
/// file name given to the function, is looked for in each directory from `directory` up.
let private resolve (directory: string) (text: string) : string list =
    let text = text.Trim().Replace('\\', '/')

    if not (text.Contains "$(") then
        filesAt (Path.GetFullPath(Path.Combine(directory, text)))
    else
        let rest = text.Substring(text.LastIndexOf ')' + 1).TrimStart('/')

        let names =
            if rest <> "" then
                [ rest ]
            else
                text.Split([| '('; ')'; ','; '\''; '"'; ' ' |], StringSplitOptions.RemoveEmptyEntries)
                |> Array.filter (fun part ->
                    Path.HasExtension part && not (Path.IsPathRooted part || part.Contains '['))
                |> List.ofArray

        // A wildcard is never looked for above: it would walk the whole disk.
        let above =
            if List.exists isWildcard names then
                [ directory ]
            else
                directoriesUp directory

        [ for name in names do
              for parent in above do
                  yield! filesAt (Path.GetFullPath(Path.Combine(parent, name))) ]

/// The items that name no file to look for: the project graph holds the first two, and a
/// package's version is in the file that names it.
let private keyedElsewhere =
    set [ "Compile"; "ProjectReference"; "PackageReference"; "PackageVersion" ]

/// Add `file`, and what it imports, to what `project`'s build has read.
let rec private readFile (project: string) (read: Read) (file: string) : Read =
    if read.Files.Contains file then
        read
    else
        let read =
            { read with
                Files = read.Files.Add file }

        // A file that is not XML builds nothing, and its bytes are in the key already.
        let root =
            try
                Option.ofObj (XDocument.Load file).Root
            with :? Xml.XmlException ->
                None

        let expandHere (read: Read) =
            expand (inFile project file read.Properties)

        let readElement (read: Read) (element: XElement) : Read =
            let parent =
                element.Parent
                |> Option.ofObj
                |> Option.map (fun parent -> parent.Name.LocalName)

            match element.Name.LocalName, parent with
            | "Import", _ when (attribute "Sdk" element).IsNone ->
                attribute "Project" element
                |> Option.toList
                |> List.collect (expandHere read)
                |> List.collect (resolve (Path.GetDirectoryName file))
                |> List.fold (readFile project) read
            | kind, Some "ItemGroup" when keyedElsewhere.Contains kind -> read
            | _, Some "ItemGroup" ->
                let named =
                    List.choose (fun name -> attribute name element) [ "Include"; "Update" ]
                    |> List.map (fun text -> file, text)

                { read with Items = named @ read.Items }
            | name, Some "PropertyGroup" ->
                // One that still mentions a property is no path this can follow.
                let values =
                    expandHere read element.Value
                    |> List.filter (fun value -> not (value.Contains "$("))

                let name = name.ToUpperInvariant()

                let conditional =
                    element.AncestorsAndSelf()
                    |> Seq.exists (fun e -> (attribute "Condition" e).IsSome || e.Name.LocalName = "Otherwise")

                let earlier =
                    if conditional || values.IsEmpty then
                        read.Properties |> Map.tryFind name |> Option.defaultValue []
                    else
                        []

                match List.distinct (values @ earlier) with
                | [] -> read
                | values ->
                    { read with
                        Properties = read.Properties.Add(name, values) }
            | _ -> read

        match root with
        | None -> read
        | Some root ->
            let sdks =
                [ yield! attribute "Sdk" root |> Option.toList
                  for element in root.Descendants() do
                      match element.Name.LocalName with
                      | "Import" -> yield! attribute "Sdk" element |> Option.toList
                      | "Sdk" -> yield! attribute "Name" element |> Option.toList
                      | _ -> () ]
                |> List.collect (fun names -> names.Split(';') |> List.ofArray)
                |> List.map (fun name -> name.Trim().Split('/')[0])

            root.Descendants()
            |> Seq.fold
                readElement
                { read with
                    Sdks = Set.union read.Sdks (Set.ofList sdks) }

/// The items the SDKs add with no project naming them.
let private defaultItems (sdks: Set<string>) : string list =
    [ if not sdks.IsEmpty then
          "**/*.resx"
      if sdks.Contains "Microsoft.NET.Sdk.Web" then
          "**/*.json"
          "**/*.config"
          "wwwroot/**" ]

/// The files `project`'s build reads besides its compile items and the projects it references:
/// the project file, every MSBuild file it imports, and every file its items name. Existing
/// files only, sorted; build output (`bin/`, `obj/`) is left out, since the build writes it.
let declaredBy (project: string) : string list =
    let project = Path.GetFullPath project

    // MSBuild reads the `.targets` after the project and the `.props` before it.
    let after, before =
        StructureFiles.implicitImportsFor project
        |> List.partition (fun file -> file.EndsWith(".targets", StringComparison.OrdinalIgnoreCase))

    let read =
        before @ (if File.Exists project then [ project ] else []) @ after
        |> List.fold
            (readFile project)
            { Files = Set.empty
              Properties = Map.empty
              Items = []
              Sdks = Set.empty }

    let directory = Path.GetDirectoryName project

    let items =
        [ for file, text in read.Items @ (defaultItems read.Sdks |> List.map (fun text -> project, text)) do
              for expanded in expand (inFile project file read.Properties) text do
                  for part in expanded.Split(';', StringSplitOptions.RemoveEmptyEntries) do
                      // `@(Other)` names another item, whose own files are read where it is declared.
                      if not (String.IsNullOrWhiteSpace part || part.Contains "@(") then
                          yield! resolve directory part ]

    Set.union read.Files (Set.ofList items)
    |> Set.filter (PathFilter.isGeneratedFor project >> not)
    |> Set.toList
