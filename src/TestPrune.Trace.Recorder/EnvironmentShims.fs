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

    /// Notes what expanding `text` reads: each variable it names between two `%`, walked as the
    /// runtime walks it. Only the name of a variable that is set is noted. Any other text may be
    /// part of a value (a variable's value is expanded too), and noted it would be stored in
    /// clear, so it notes the whole environment instead: it would expand once it were a variable.
    static member internal NoteExpansionWith(state: RecorderState, text: string) : unit =
        let rec walk (from: int) =
            let start = text.IndexOf('%', from)
            let finish = if start < 0 then -1 else text.IndexOf('%', start + 1)

            if finish >= 0 then
                let name = text.Substring(start + 1, finish - start - 1)

                if name = "" then
                    walk finish
                elif isNull (Environment.GetEnvironmentVariable name) then
                    EnvironmentShims.NoteAllWith state
                    walk finish
                else
                    EnvironmentShims.NoteVariableWith(state, name)
                    walk (finish + 1)

        if not (isNull state) && not (isNull text) then
            walk 0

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

    /// Shim for `Environment.ExpandEnvironmentVariables(string)`.
    static member Environment_ExpandEnvironmentVariables(name: string) : string =
        EnvironmentShims.NoteExpansionWith(Runtime.state, name)
        Environment.ExpandEnvironmentVariables name
