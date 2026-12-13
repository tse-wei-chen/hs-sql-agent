namespace HsSqlAgent.SqlCore.Core.Pipeline

open System
open HsSqlAgent.SqlCore.Core.Compilation
open HsSqlAgent.SqlCore.Enums
open HsSqlAgent.SqlCore.Models
open HsSqlAgent.SqlCore.Rewrite

module private LegacyCompilerProfile =

    let private validateProfile provider (profile: SqlProviderCapabilityProfile | null) mismatchMessage =
        match profile with
        | null -> ()
        | profile ->
            match SqlProviderCapabilityProfileRules.ValidationIssue(profile, provider) with
            | SqlProviderCapabilityProfileValidationIssue.None -> ()
            | SqlProviderCapabilityProfileValidationIssue.ProviderMismatch ->
                raise (SqlCompilationException(mismatchMessage profile))
            | SqlProviderCapabilityProfileValidationIssue.NegativeCompatibilityLevel ->
                raise (SqlCompilationException("Provider compatibility level must be non-negative."))
            | value -> invalidOp ("Unsupported capability profile validation issue '" + string value + "'.")

    let validateSource (parsed: ParsedStatement) =
        validateProfile parsed.SourceDialect parsed.SourceProfile (fun profile ->
            "Source capability profile declares provider " + string profile.Provider
            + ", but parsed SQL declares source dialect " + string parsed.SourceDialect + ".")

    let validateTarget targetProvider (targetProfile: SqlProviderCapabilityProfile | null) =
        validateProfile targetProvider targetProfile (fun profile ->
            "Target capability profile declares provider " + string profile.Provider
            + ", but compilation targets " + string targetProvider + ".")

[<Sealed>]
type CoreSqlCompiler private () =

    static member CreateDefault() = CoreSqlCompiler()

    member this.Compile(
        parsed: ParsedStatement,
        targetProvider: SqlAgentToolType,
        validationContext: SqlPlanValidationContext,
        executionPolicy: SqlExecutionPlanPolicy) : CompiledSqlCommand =
        this.Compile(parsed, targetProvider, validationContext, executionPolicy, null)

    member _.Compile(
        parsed: ParsedStatement,
        targetProvider: SqlAgentToolType,
        validationContext: SqlPlanValidationContext,
        executionPolicy: SqlExecutionPlanPolicy,
        targetProfile: SqlProviderCapabilityProfile | null) : CompiledSqlCommand =
        ArgumentNullException.ThrowIfNull(parsed)
        LegacyCompilerProfile.validateSource parsed
        LegacyCompilerProfile.validateTarget targetProvider targetProfile
        RewriteFacadeAdapter.compileQueryParsedValidated
            parsed
            targetProvider
            targetProfile
            validationContext
            executionPolicy

[<Sealed>]
type CoreDmlCompiler private () =

    static member CreateDefault() = CoreDmlCompiler()

    member private _.CompileCore(
        parsed: ParsedStatement,
        targetProvider: SqlAgentToolType,
        validationContext: SqlPlanValidationContext,
        policy: DmlCompilationPolicy | null,
        targetProfile: SqlProviderCapabilityProfile | null,
        conflictTargetAssurance: DmlConflictTargetAssurance | null) : CompiledSqlCommand =
        ArgumentNullException.ThrowIfNull(parsed)
        LegacyCompilerProfile.validateSource parsed
        LegacyCompilerProfile.validateTarget targetProvider targetProfile
        RewriteFacadeAdapter.compileDmlParsedValidated
            parsed
            targetProvider
            targetProfile
            validationContext
            policy
            conflictTargetAssurance

    member this.Compile(
        parsed: ParsedStatement,
        targetProvider: SqlAgentToolType,
        validationContext: SqlPlanValidationContext) : CompiledSqlCommand =
        this.CompileCore(parsed, targetProvider, validationContext, null, null, null)

    member this.Compile(
        parsed: ParsedStatement,
        targetProvider: SqlAgentToolType,
        validationContext: SqlPlanValidationContext,
        policy: DmlCompilationPolicy | null) : CompiledSqlCommand =
        this.CompileCore(parsed, targetProvider, validationContext, policy, null, null)

    member this.Compile(
        parsed: ParsedStatement,
        targetProvider: SqlAgentToolType,
        validationContext: SqlPlanValidationContext,
        targetProfile: SqlProviderCapabilityProfile | null) : CompiledSqlCommand =
        this.CompileCore(parsed, targetProvider, validationContext, null, targetProfile, null)

    member this.Compile(
        parsed: ParsedStatement,
        targetProvider: SqlAgentToolType,
        validationContext: SqlPlanValidationContext,
        conflictTargetAssurance: DmlConflictTargetAssurance | null) : CompiledSqlCommand =
        this.CompileCore(parsed, targetProvider, validationContext, null, null, conflictTargetAssurance)

    member this.Compile(
        parsed: ParsedStatement,
        targetProvider: SqlAgentToolType,
        validationContext: SqlPlanValidationContext,
        policy: DmlCompilationPolicy | null,
        targetProfile: SqlProviderCapabilityProfile | null) : CompiledSqlCommand =
        this.CompileCore(parsed, targetProvider, validationContext, policy, targetProfile, null)

    member this.Compile(
        parsed: ParsedStatement,
        targetProvider: SqlAgentToolType,
        validationContext: SqlPlanValidationContext,
        policy: DmlCompilationPolicy | null,
        conflictTargetAssurance: DmlConflictTargetAssurance | null) : CompiledSqlCommand =
        this.CompileCore(parsed, targetProvider, validationContext, policy, null, conflictTargetAssurance)

    member this.Compile(
        parsed: ParsedStatement,
        targetProvider: SqlAgentToolType,
        validationContext: SqlPlanValidationContext,
        targetProfile: SqlProviderCapabilityProfile | null,
        conflictTargetAssurance: DmlConflictTargetAssurance | null) : CompiledSqlCommand =
        this.CompileCore(parsed, targetProvider, validationContext, null, targetProfile, conflictTargetAssurance)

    member this.Compile(
        parsed: ParsedStatement,
        targetProvider: SqlAgentToolType,
        validationContext: SqlPlanValidationContext,
        policy: DmlCompilationPolicy | null,
        targetProfile: SqlProviderCapabilityProfile | null,
        conflictTargetAssurance: DmlConflictTargetAssurance | null) : CompiledSqlCommand =
        this.CompileCore(
            parsed,
            targetProvider,
            validationContext,
            policy,
            targetProfile,
            conflictTargetAssurance)
