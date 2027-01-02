/// The API signature of one checked file: everything it declares that a later file of its
/// project, or a project referencing its project, can type-check against.
///
/// The check-result cache keys a file by what came before it. Keying that by the earlier
/// files' CONTENT means a comment or a function body edited in an early file invalidates
/// every file after it, and every file of every project downstream, although none of them
/// can tell the difference. Keyed by this signature instead, those files keep their
/// results, and only an edit that changes a declaration reaches them.
///
/// The signature covers every declaration at every accessibility (a later file of the
/// same assembly sees `internal`, and a namespace's private types), with the attributes and
/// their arguments, literal values, union cases, record and class fields, members with
/// their parameter names and types, generic constraints, extension members and XML docs.
/// It leaves out bodies, comments and positions, and names a path inside the checkout
/// relative to its root.
///
/// It refuses (returns None, so the caller falls back to the file's content) whenever a
/// declaration-only hash cannot stand for the file:
/// - an `inline` value or member, whose body is part of what its callers compile;
/// - an `assembly:` attribute (`InternalsVisibleTo` decides what a referencing project
///   sees), which FCS does not report as a declaration of the file;
/// - a check with errors, whose declarations FCS may have recovered only in part;
/// - a result without typed results, or any symbol FCS cannot describe.
module internal FsHotWatch.ApiSignature

open System
open System.Collections.Generic
open System.IO
open System.Reflection.Metadata
open System.Reflection.PortableExecutable
open FSharp.Compiler.Symbols
open FSharp.Compiler.Diagnostics
open System.Text.RegularExpressions
open FsHotWatch.Events

let private accessText (access: FSharpAccessibility) =
    if access.IsPublic then "public"
    elif access.IsInternal then "internal"
    else "private"

let private entityName (entity: FSharpEntity) =
    entity.TryFullName |> Option.defaultValue entity.DisplayName

/// The parameter attributes by which the compiler fills an argument from the call site.
let private callerInfo =
    set
        [ "System.Runtime.CompilerServices.CallerFilePathAttribute"
          "System.Runtime.CompilerServices.CallerLineNumberAttribute"
          "System.Runtime.CompilerServices.CallerMemberNameAttribute" ]

/// The full name of the type a custom attribute constructs, when its constructor is a
/// reference to a type in another assembly, as a caller-info attribute is everywhere but
/// in the core library that declares it; `""` otherwise.
let private referencedAttributeName (metadata: MetadataReader) (attribute: CustomAttributeHandle) =
    let constructor = (metadata.GetCustomAttribute attribute).Constructor

    let parent =
        Some constructor
        |> Option.filter (fun handle -> handle.Kind = HandleKind.MemberReference)
        |> Option.map (fun handle -> metadata.GetMemberReference(MemberReferenceHandle.op_Explicit handle).Parent)
        |> Option.filter (fun handle -> handle.Kind = HandleKind.TypeReference)
        |> Option.map (fun handle -> metadata.GetTypeReference(TypeReferenceHandle.op_Explicit handle))

    parent
    |> Option.map (fun reference -> metadata.GetString reference.Namespace + "." + metadata.GetString reference.Name)
    |> Option.defaultValue ""

/// For each constructor of the top-level type `fullName` in the assembly at `path`, which of
/// its parameters carry a caller-info attribute, read from the assembly's metadata.
let private readConstructorShapes (path: string) (fullName: string) : bool list list =
    // `using`, not `use`: the reader owns the stream it is given, and disposes it.
    using (new PEReader(File.OpenRead path)) (fun pe ->
        let metadata = pe.GetMetadataReader()

        let named (definition: TypeDefinition) =
            definition.GetDeclaringType().IsNil
            && metadata.GetString definition.Namespace
               + "."
               + metadata.GetString definition.Name = fullName

        let shapeOf (method: MethodDefinition) =
            let mutable signature = metadata.GetBlobReader method.Signature
            signature.ReadSignatureHeader() |> ignore
            let count = signature.ReadCompressedInteger()

            // A parameter row's sequence number is its 1-based position; 0 is the return value.
            let callerFilled =
                method.GetParameters()
                |> Seq.map metadata.GetParameter
                |> Seq.filter (fun parameter ->
                    parameter.GetCustomAttributes()
                    |> Seq.exists (fun a -> callerInfo.Contains(referencedAttributeName metadata a)))
                |> Seq.map (fun parameter -> parameter.SequenceNumber)
                |> Set.ofSeq

            List.init count (fun i -> callerFilled.Contains(i + 1))

        metadata.TypeDefinitions
        |> Seq.map metadata.GetTypeDefinition
        |> Seq.filter named
        |> Seq.collect (fun definition -> definition.GetMethods() |> Seq.map metadata.GetMethodDefinition)
        |> Seq.filter (fun method -> metadata.GetString method.Name = ".ctor")
        |> Seq.map shapeOf
        |> List.ofSeq)

let private assemblyHasher = CheckCache.FileContentHasher()

/// `readConstructorShapes`, once per assembly content and type.
let private constructorShapesCache =
    System.Collections.Concurrent.ConcurrentDictionary<string * string * string, bool list list>()

/// Which parameters of each constructor of `attributeType` carry a caller-info attribute,
/// read from the metadata of the assembly on disk that declares it (cached by its bytes).
///
/// FCS reports no caller-info attribute on a constructor parameter, imported from IL or
/// declared in F# alike (`FSharpParameter.Attributes` is empty for xUnit's `Fact`, and for
/// an F# `[<CallerLineNumber>]` parameter), so only a type with metadata on disk can be
/// read: one declared in the project being checked has none, and its attribute is rendered
/// as FCS formats it. The bytes read are a referenced assembly's, which the key already
/// names; and a later file cannot observe an attribute's constructor arguments anyway,
/// except those FCS itself interprets (`Obsolete`, `Experimental`, `CompilerMessage`),
/// none of which takes caller information.
let private constructorShapes (attributeType: FSharpEntity) : bool list list =
    // A nested type is named otherwise in metadata (`readConstructorShapes` reads top-level
    // types only), so it finds no constructor and is rendered as FCS formats it.
    match attributeType.Assembly.FileName, attributeType.TryFullName with
    | Some path, Some fullName when File.Exists path ->
        constructorShapesCache.GetOrAdd(
            (path, assemblyHasher.Hash path, fullName),
            fun _ -> readConstructorShapes path fullName
        )
    | _ -> []

/// Which of `a`'s constructor arguments the compiler filled from the call site, by
/// position; None when no constructor with that many parameters takes one, or when the
/// constructors with that many disagree on which.
let private callerFilled (a: FSharpAttribute) : bool list option =
    let count = a.ConstructorArguments.Count

    let shapes =
        constructorShapes a.AttributeType
        |> List.filter (fun parameters -> parameters.Length = count)
        |> List.distinct

    match shapes with
    | [ filled ] when List.contains true filled -> Some filled
    | _ -> None

/// An attribute as a later file can observe it. An argument the compiler filled from the
/// call site (`[<CallerFilePath>]`, `[<CallerLineNumber>]`, `[<CallerMemberName>]`, as
/// xUnit v3's `Fact` and `Theory` take) names where the attribute is written, not anything
/// a later file types against: it is rendered as `<caller>`, so a line added above a test
/// does not re-key every later file of its project (AUTOMATION-1664).
let private attributeText (a: FSharpAttribute) =
    match callerFilled a with
    | None -> a.Format FSharpDisplayContext.Empty
    | Some filled ->
        let positional =
            Seq.zip filled a.ConstructorArguments
            |> Seq.map (fun (isCaller, (_, value)) -> if isCaller then "<caller>" else sprintf "%A" value)

        let named =
            a.NamedArguments |> Seq.map (fun (_, name, _, value) -> $"%s{name} = %A{value}")

        let arguments = String.concat ", " (Seq.append positional named)
        $"[<%s{entityName a.AttributeType} (%s{arguments})>]"

let private attributesText (attributes: IList<FSharpAttribute>) =
    attributes |> Seq.map attributeText |> Seq.sort |> String.concat ", "

let rec private typeText (t: FSharpType) : string =
    let args (separator: string) =
        t.GenericArguments |> Seq.map typeText |> String.concat separator

    if t.IsGenericParameter then
        "'" + t.GenericParameter.Name
    elif t.IsFunctionType then
        "(" + args " -> " + ")"
    elif t.IsTupleType then
        (if t.IsStructTupleType then "struct (" else "(") + args " * " + ")"
    elif t.IsAnonRecordType then
        Seq.zip t.AnonRecordTypeDetails.SortedFieldNames t.GenericArguments
        |> Seq.map (fun (name, arg) -> $"%s{name}: %s{typeText arg}")
        |> String.concat "; "
        |> sprintf "{| %s |}"
    else
        // Every other type names a definition; one that did not would throw here, and a
        // file whose declarations cannot be described has no signature.
        entityName t.TypeDefinition + "<" + args ", " + ">"

let private literalText (value: obj option) =
    value |> Option.map (sprintf " = %A") |> Option.defaultValue ""

/// A declaration of the checked file carries its doc text; only a referenced assembly's
/// symbol points at an XML file instead.
let private docText (doc: FSharpXmlDoc) =
    (match doc with
     | FSharpXmlDoc.FromXmlText text -> text.UnprocessedLines
     | _ -> [||])
    |> String.concat "\n"

/// The names whose condition holds, space-separated.
let private named (conditions: (bool * string) list) =
    conditions
    |> List.choose (fun (holds, name) -> if holds then Some name else None)
    |> String.concat " "

let private constraintText (c: FSharpGenericParameterConstraint) =
    let flags =
        named
            [ c.IsSupportsNullConstraint, "null"
              c.IsNotSupportsNullConstraint, "not-null"
              c.IsNonNullableValueTypeConstraint, "struct"
              c.IsReferenceTypeConstraint, "not-struct"
              c.IsComparisonConstraint, "comparison"
              c.IsEqualityConstraint, "equality"
              c.IsUnmanagedConstraint, "unmanaged"
              c.IsRequiresDefaultConstructorConstraint, "new"
              c.IsAllowsRefStructConstraint, "allows-ref-struct" ]

    let typed =
        [ if c.IsCoercesToConstraint then
              ":> " + typeText c.CoercesToTarget
          if c.IsEnumConstraint then
              "enum " + typeText c.EnumConstraintTarget
          if c.IsDelegateConstraint then
              "delegate "
              + typeText c.DelegateConstraintData.DelegateTupledArgumentType
              + " "
              + typeText c.DelegateConstraintData.DelegateReturnType
          // A member constraint needs an inline member, and a defaults-to or simple-choice
          // constraint occurs only in FSharp.Core: none of them reaches a file with a
          // signature, and one that did would not be told apart, so it refuses instead.
          if c.IsMemberConstraint || c.IsDefaultsToConstraint || c.IsSimpleChoiceConstraint then
              failwith "a constraint the signature does not render" ]

    flags + " " + String.concat "; " typed

let private genericsText (parameters: IList<FSharpGenericParameter>) =
    parameters
    |> Seq.map (fun g ->
        let constraints = g.Constraints |> Seq.map constraintText |> String.concat ", "
        $"'%s{g.Name} [%b{g.IsSolveAtCompileTime} %b{g.IsMeasure}] when (%s{constraints}) [%s{attributesText g.Attributes}]")
    |> String.concat ", "

let private memberText (m: FSharpMemberOrFunctionOrValue) =
    let parameters =
        m.CurriedParameterGroups
        |> Seq.map (
            Seq.map (fun p ->
                let flags =
                    named
                        [ p.IsOptionalArg, "optional"
                          p.IsParamArrayArg, "params"
                          p.IsOutArg, "out"
                          p.IsInArg, "in" ]

                let name = defaultArg p.Name "_"

                $"%s{name} [%s{flags}] : %s{typeText p.Type} [%s{attributesText p.Attributes}]")
            >> String.concat ", "
        )
        |> String.concat " | "

    let flags =
        named
            [ m.IsInstanceMember, "instance"
              m.IsMutable, "mutable"
              m.IsExtensionMember, "extension"
              m.IsOverrideOrExplicitInterfaceImplementation, "override"
              m.IsDispatchSlot, "abstract"
              m.IsConstructor, "new"
              m.IsProperty, "property"
              m.HasGetterMethod, "get"
              m.HasSetterMethod, "set"
              m.IsEvent, "event"
              m.IsActivePattern, "pattern"
              m.IsCompilerGenerated, "generated" ]

    let declaring = m.DeclaringEntity |> Option.map entityName |> Option.defaultValue ""

    let extending =
        if m.IsExtensionMember then
            m.ApparentEnclosingEntity |> Option.map entityName |> Option.defaultValue ""
        else
            ""

    let returned = typeText m.ReturnParameter.Type

    $"val %s{declaring}.%s{m.CompiledName}/%s{m.DisplayName} on %s{extending} [%s{flags}] %s{accessText m.Accessibility} <%s{genericsText m.GenericParameters}> (%s{parameters}) : %s{typeText m.FullType} -> %s{returned}%s{literalText m.LiteralValue} [%s{attributesText m.Attributes}] [%s{attributesText m.ReturnParameter.Attributes}] %s{docText m.XmlDoc}"

let private fieldText (f: FSharpField) =
    let flags =
        named
            [ f.IsStatic, "static"
              f.IsMutable, "mutable"
              f.IsVolatile, "volatile"
              f.IsCompilerGenerated, "generated"
              f.IsDefaultValue, "default" ]

    $"%s{f.Name} [%s{flags}] %s{accessText f.Accessibility} : %s{typeText f.FieldType}%s{literalText f.LiteralValue} [%s{attributesText f.PropertyAttributes}] [%s{attributesText f.FieldAttributes}] %s{docText f.XmlDoc}"

let private entityText (entity: FSharpEntity) =
    let kinds =
        named
            [ entity.IsNamespace, "namespace"
              entity.IsFSharpModule, "module"
              entity.IsFSharpRecord, "record"
              entity.IsFSharpUnion, "union"
              entity.IsFSharpAbbreviation, "abbreviation"
              entity.IsFSharpExceptionDeclaration, "exception"
              entity.IsEnum, "enum"
              entity.IsDelegate, "delegate"
              entity.IsInterface, "interface"
              entity.IsClass, "class"
              entity.IsValueType, "struct"
              entity.IsMeasure, "measure"
              entity.IsAbstractClass, "abstract"
              entity.IsOpaque, "opaque" ]

    let body =
        [ if entity.IsFSharpAbbreviation then
              "= " + typeText entity.AbbreviatedType
          elif not entity.IsNamespace then
              match entity.BaseType with
              | Some baseType when not entity.IsFSharpModule -> "inherit " + typeText baseType
              | _ -> ()

              yield! entity.DeclaredInterfaces |> Seq.map (fun i -> "interface " + typeText i)
              yield! entity.FSharpFields |> Seq.map (fun f -> "field " + fieldText f)

              yield!
                  entity.UnionCases
                  |> Seq.map (fun case ->
                      let fields = case.Fields |> Seq.map fieldText |> String.concat " * "

                      $"case %s{case.Name} %s{accessText case.Accessibility} of %s{fields} [%s{attributesText case.Attributes}] %s{docText case.XmlDoc}")

              // Ordinal order: FCS enumerates members in an order that is not stable across
              // processes, and a signature filed by one process is compared with a live one in
              // another (ADR-059 §17). Member order is not observable to a later file.
              yield!
                  entity.MembersFunctionsAndValues
                  |> Seq.map memberText
                  |> Seq.sortWith (fun a b -> String.CompareOrdinal(a, b))

              yield!
                  entity.NestedEntities
                  |> Seq.map (fun nested -> "nested " + entityName nested)
                  |> Seq.sortWith (fun a b -> String.CompareOrdinal(a, b)) ]

    $"entity %s{entityName entity} [%s{kinds}] %s{accessText entity.Accessibility} <%s{genericsText entity.GenericParameters}> [%s{attributesText entity.Attributes}] %s{docText entity.XmlDoc}\n  "
    + String.concat "\n  " body

let private assemblyAttribute = Regex(@"\[<\s*assembly\s*:", RegexOptions.Compiled)

let private isInline (m: FSharpMemberOrFunctionOrValue) =
    match m.InlineAnnotation with
    | FSharpInlineAnnotation.NeverInline
    | FSharpInlineAnnotation.OptionalInline -> false
    | _ -> true

/// Whether a later file can tell where in the file `m` is declared: a module's values and
/// extension members can hide, or be hidden by, another declaration of the same name. A
/// type's own members cannot.
let private isPlaced (m: FSharpMemberOrFunctionOrValue) =
    m.IsExtensionMember
    || (match m.DeclaringEntity with
        | Some entity -> entity.IsFSharpModule
        | None -> true)

/// The declarations of a checked file without errors, or None when it has an inline member.
///
/// In source order: where two declarations offer a later file one name (a field of two
/// records, a case of two unions), it gets the last one (AUTOMATION-1566). The members of
/// types follow in ordinal order.
let private declarationsOf (results: FSharp.Compiler.CodeAnalysis.FSharpCheckFileResults) : string option =
    let placed = List<struct (int * int * string)>()
    let members = HashSet<string>(StringComparer.Ordinal)
    let mutable inlined = false

    // Every declaration of the file is a symbol use at its definition. A value bound
    // inside a body is one too, so only module values and members count.
    for symbolUse in results.GetAllUsesOfAllSymbolsInFile() do
        if symbolUse.IsFromDefinition then
            let range = symbolUse.Range

            let place (line: string) =
                placed.Add(struct (range.StartLine, range.StartColumn, line))

            match symbolUse.Symbol with
            | :? FSharpEntity as entity -> place (entityText entity)
            | :? FSharpMemberOrFunctionOrValue as m when m.IsModuleValueOrMember ->
                if isInline m then
                    inlined <- true

                if isPlaced m then
                    place (memberText m)
                else
                    members.Add(memberText m) |> ignore
            | :? FSharpField as field ->
                let owner = field.DeclaringEntity |> Option.map entityName |> Option.defaultValue ""
                place $"field %s{owner}.%s{fieldText field}"
            | :? FSharpUnionCase as case -> place $"case %s{entityName case.DeclaringEntity}.%s{case.Name}"
            | :? FSharpActivePatternCase as case ->
                let group = String.concat "|" case.Group.Names

                place $"pattern %s{case.Name} %s{group} : %s{typeText case.Group.OverallType}"
            | _ -> ()

    if inlined then
        None
    else
        // Declarations at one position (what the compiler generates for a type is at its name)
        // are in ordinal order, since FCS's own is not stable across processes.
        let inSourceOrder =
            placed
            |> Seq.sortWith (fun (struct (lineA, columnA, a)) (struct (lineB, columnB, b)) ->
                match compare struct (lineA, columnA) struct (lineB, columnB) with
                | 0 -> String.CompareOrdinal(a, b)
                | order -> order)
            |> Seq.map (fun (struct (_, _, line)) -> line)
            |> Seq.distinct

        let membersInOrder =
            members |> Seq.sortWith (fun a b -> String.CompareOrdinal(a, b))

        Some(Seq.append inSourceOrder membersInOrder |> String.concat "\n")

/// The text `ofResult` hashes, or None when the file has no signature of its own.
///
/// Rendered with the checkout root replaced by `PathToken.Token` wherever it stands as a whole
/// path prefix (`PathToken.tokenize`, the rule portable records are named by), after
/// any virtual path is made real (`FileCheckResult.textToReal`). An attribute whose
/// constructor takes `[<CallerFilePath>]` (xUnit v3's `Fact`, `Theory`) carries the
/// file's absolute path, and so did the signature: every file after such a file was keyed
/// per checkout (AUTOMATION-1664). A literal or a doc comment naming a path inside the
/// checkout is named the same way. `repoRoot` None renders every path as written.
let signatureText (repoRoot: string option) (result: FileCheckResult) : string option =
    match result.CheckResults with
    | ParseOnly _ -> None
    | Replayed _ -> raise (ReplayedResultException("ApiSignature.signatureText", "(a replayed check)"))
    | _ when assemblyAttribute.IsMatch result.Source -> None
    | FullCheck(_, results) ->
        // FCS can throw from a symbol property on partially-checked code. A file it cannot
        // describe has no signature, so its content stands in.
        try
            let hasErrors =
                results.Diagnostics
                |> Array.exists (fun d -> d.Severity = FSharpDiagnosticSeverity.Error)

            if hasErrors then
                None
            else
                declarationsOf results
                |> Option.map (fun text ->
                    let real = FileCheckResult.textToReal result text

                    match repoRoot with
                    | Some root ->
                        PathToken.tokenize
                            (System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath root))
                            real
                    | None -> real)
        with ex ->
            Logging.debug "cache" $"api signature unavailable (%s{ex.GetType().Name}): %s{ex.Message}"
            None

/// The API signature hash of a checked file, or None when the file has no signature of its
/// own and its content must stand in for it.
let ofResult (repoRoot: string option) (result: FileCheckResult) : string option =
    match result.CheckResults with
    // The signature the filed check declared (ADR-059 §17).
    | Replayed outputs -> outputs.ApiSignature
    | _ -> signatureText repoRoot result |> Option.map CheckCache.sha256Hex
