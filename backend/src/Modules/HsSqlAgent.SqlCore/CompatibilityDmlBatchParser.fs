namespace HsSqlAgent.SqlCore.SqlParsing

open System
open System.Collections.Generic
open HsSqlAgent.SqlCore.Core.Compilation
open HsSqlAgent.SqlCore.Core.Pipeline
open HsSqlAgent.SqlCore.Enums
open HsSqlAgent.SqlCore.Models
open HsSqlAgent.SqlCore.Rewrite
open HsSqlAgent.SqlCore.Rewrite.RewriteLexer

/// CLR-friendly non-empty ordered DML batch. Statements are parsed independently by the existing
/// closed F# parser; the batch boundary is only responsible for lexer-aware statement separation.
[<Sealed>]
type ParsedDmlBatch private (statements: ParsedStatement array) =
    member _.Statements : IReadOnlyList<ParsedStatement> = statements
    member _.Count = statements.Length
    static member internal Create(statements: ParsedStatement array) = ParsedDmlBatch(statements)

/// Parses one or more semicolon-separated DML statements without ever splitting raw SQL text on
/// semicolons. The existing provider-aware lexer identifies only top-level statement terminators,
/// so semicolons inside literals, quoted identifiers and comments remain part of the statement.
[<AbstractClass; Sealed>]
type CoreDmlBatchTextParser private () =

    static member ParseDmlBatch(sql: string, sourceDialect: SqlAgentToolType) =
        CoreDmlBatchTextParser.ParseDmlBatch(sql, sourceDialect, null)

    static member ParseDmlBatch(
        sql: string,
        sourceDialect: SqlAgentToolType,
        sourceProfile: SqlProviderCapabilityProfile | null) =
        ArgumentNullException.ThrowIfNull(sql)
        if String.IsNullOrWhiteSpace(sql) then
            raise (SqlParseException("DML SQL text cannot be empty."))

        CoreSqlTextParser.ValidateSourceProfile(sourceDialect, sourceProfile)
        RewriteResourceBudget.withCompilation (fun () ->
            let lexical = RewriteFacadeAdapter.sourceLexicalSemantics sourceDialect sourceProfile
            let tokens =
                RewriteResourceBudget.withStage "Parsing" SqlDiagnosticStage.Parse (fun () ->
                    RewriteLexer.tokenizeWith lexical sql)
            let statements = ResizeArray<ParsedStatement>()
            let mutable segmentStart = 0
            let mutable segmentTokenCount = 0

            let addSegment finish =
                let raw = sql.Substring(segmentStart, finish - segmentStart)
                if String.IsNullOrWhiteSpace(raw) then
                    raise (SqlParseException("DML batch contains an empty statement."))
                // Nested text-parser calls must reuse the enclosing compilation
                // session so each statement consumes the same aggregate quota.
                let parsed = CoreSqlTextParser.ParseDml(raw.Trim(), sourceDialect, sourceProfile)
                statements.Add(parsed)

            RewriteResourceBudget.withStage "BatchSplit" SqlDiagnosticStage.Parse (fun () ->
                for token in tokens do
                    RewriteResourceBudget.checkpoint ()
                    match token.Kind with
                    | Symbol ';' ->
                        if segmentTokenCount = 0 then
                            raise (SqlParseException("DML batch contains an empty statement."))
                        addSegment token.Start
                        segmentStart <- token.Start + token.Length
                        segmentTokenCount <- 0
                    | End ->
                        if segmentTokenCount > 0 then
                            addSegment token.Start
                    | _ ->
                        segmentTokenCount <- segmentTokenCount + 1

                if statements.Count = 0 then
                    raise (SqlParseException("DML batch must contain at least one INSERT, UPDATE, or DELETE statement."))

                ParsedDmlBatch.Create(statements.ToArray())))
