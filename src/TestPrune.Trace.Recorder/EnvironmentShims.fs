namespace TestPrune.Trace.Recorder

open System
open System.Collections

// The shims are named `<Type>_<Method>` because the weaver rewrites `call Type::Method` into
// `call <shim class>::Type_Method` by that name: the underscore is the contract, not a style
// slip, so MemberNames is off for the shim members of this file.
// fsharplint:disable MemberNames
/// Call-site replacements for `Environment`'s variable readers. A read of one variable notes its
/// name; its value is never recorded here, and ingestion keeps only a hash of what the host
/// launched the run with. A read that names no variable (the whole environment) or reads a
/// user's or machine's variables notes the whole environment, which makes the trace incomplete.
[<AbstractClass; Sealed>]
type EnvironmentShims =
    /// Notes the variable `name` on `state`'s note scope. Never throws.
    static member internal NoteVariableWith(state: RecorderState, name: string) : unit =
        if not (isNull state) && not (String.IsNullOrEmpty name) then
            state.NoteScope().Inputs.TryAdd(struct (Contract.EnvironmentVariableKind, name), 0uy)
            |> ignore

    /// Notes a read of the whole environment on `state`'s note scope. Never throws.
    static member internal NoteAllWith(state: RecorderState) : unit =
        if not (isNull state) then
            state.NoteScope().Inputs.TryAdd(struct (Contract.WholeEnvironmentKind, "*"), 0uy)
            |> ignore

    /// Shim for `Environment.GetEnvironmentVariable(string)`.
    static member Environment_GetEnvironmentVariable(name: string) : string =
        EnvironmentShims.NoteVariableWith(Runtime.state, name)
        Environment.GetEnvironmentVariable name

    /// Shim for `Environment.GetEnvironmentVariable(string, EnvironmentVariableTarget)`.
    static member Environment_GetEnvironmentVariable(name: string, target: EnvironmentVariableTarget) : string =
        if target = EnvironmentVariableTarget.Process then
            EnvironmentShims.NoteVariableWith(Runtime.state, name)
        else
            EnvironmentShims.NoteAllWith Runtime.state

        Environment.GetEnvironmentVariable(name, target)

    /// Shim for `Environment.GetEnvironmentVariables()`.
    static member Environment_GetEnvironmentVariables() : IDictionary =
        EnvironmentShims.NoteAllWith Runtime.state
        Environment.GetEnvironmentVariables()

    /// Shim for `Environment.GetEnvironmentVariables(EnvironmentVariableTarget)`.
    static member Environment_GetEnvironmentVariables(target: EnvironmentVariableTarget) : IDictionary =
        EnvironmentShims.NoteAllWith Runtime.state
        Environment.GetEnvironmentVariables target

    /// Shim for `Environment.ExpandEnvironmentVariables(string)`. Every text between two `%` is
    /// noted, which covers each variable it can expand.
    static member Environment_ExpandEnvironmentVariables(name: string) : string =
        if not (isNull name) then
            for part in name.Split '%' do
                EnvironmentShims.NoteVariableWith(Runtime.state, part)

        Environment.ExpandEnvironmentVariables name
