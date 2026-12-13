namespace HsSqlAgent.SqlCore.Rewrite

open System
open System.Collections.Generic
open HsSqlAgent.SqlCore.Catalog
open HsSqlAgent.SqlCore.Core.Compilation
open HsSqlAgent.SqlCore.Enums
open HsSqlAgent.SqlCore.Models
open HsSqlAgent.SqlCore.Script
open HsSqlAgent.SqlCore.Rewrite.RewriteSchemaAnalyzer

/// Stage-local View JOIN proof; FROM instances and physical dependency identities stay distinct.
module internal RewriteViewJoinProof =

    /// New relational comparisons require a proven PostgreSQL scalar
    /// operator, rather than accepting arbitrary same-name SQL type tags.
    /// Existing equality / NULL-safe equality retain their prior contract.
    let provenOnComparison op (typeName: string) =
        let name = typeName.ToUpperInvariant()
        let ordered =
            List.contains name
                ["SMALLINT"; "INT"; "INTEGER"; "BIGINT"; "REAL";
                 "DOUBLE PRECISION"; "TEXT"; "DATE"]
            || name.StartsWith("VARCHAR(", StringComparison.Ordinal)
            || name.StartsWith("CHAR(", StringComparison.Ordinal)
            || name.StartsWith("DECIMAL(", StringComparison.Ordinal)
            || name.StartsWith("NUMERIC(", StringComparison.Ordinal)
        let scalar = ordered || List.contains name ["BOOLEAN"; "UUID"]
        match op with
        | OrdinaryEquality | NullSafeEquality -> true
        | OrdinaryInequality | NullSafeInequality -> scalar
        | LessThan | LessThanOrEqual | GreaterThan | GreaterThanOrEqual -> ordered

    /// PostgreSQL cannot generally plan FULL JOIN without a joinable
    /// cross-input equality. OR alternatives do not establish a mandatory
    /// equality, even when some OR branches individually contain one.
    /// This is stricter than SQL parsing: it proves a usable View contract.
    let hasFullJoinEquiAnchor
            (condition: ViewJoinCriteria)
            (crossEqui: ViewPredicateColumn -> ViewPredicateColumn -> bool) =
        let rec mandatory node =
            RewriteResourceBudget.checkpoint ()
            match node with
            | OnCompare(left, OrdinaryEquality, right) -> crossEqui left right
            | OnCompare _ -> false
            | OnAnd(left, right) -> mandatory left || mandatory right
            | OnOr _ -> false
        match condition with
        | UsingKeys keys -> not keys.IsEmpty
        | OnEquality comparisons ->
            comparisons |> List.exists (fun (left, op, right) ->
                op = OrdinaryEquality && crossEqui left right)
        | OnBoolean expression -> mandatory expression

    /// Collect every typed comparison leaf while keeping the original
    /// OnBoolean tree intact for SQL three-valued Boolean semantics.
    /// Every leaf, including alternate OR branches, must prove its
    /// source binding and physical dependency independently.
    let rec viewOnLeaves predicate =
        RewriteResourceBudget.checkpoint ()
        match predicate with
        | OnCompare(left, op, right) -> [left, op, right]
        | OnAnd(left, right)
        | OnOr(left, right) ->
            viewOnLeaves left @ viewOnLeaves right

    let viewOnCriteriaLeaves condition =
        match condition with
        | OnEquality pairs -> pairs
        | OnBoolean predicate -> viewOnLeaves predicate
        | UsingKeys _ -> []

    /// One equality operand binds to one side of the *current* join edge.
    /// A prior merged USING column can own several physical dependencies
    /// without losing its single stage-visible SQL name or type.
    type private ViewStageOnSide =
        | PriorStage
        | IntroducedSource

    type private ViewStageOnOperand =
        { Side: ViewStageOnSide
          TypeName: string
          Lineage: (SqlCatalogQualifiedName * string) list }

    /// FROM instance and physical relation have different identities.
    /// Only instance indices can determine JOIN sides / null extension.
    /// Persistent Catalog dependencies still refer to the physical owner.
    type ViewInstanceField =
        { Output: SqlCatalogColumn
          SourceIndex: int
          PhysicalName: string
          Lineage: (SqlCatalogQualifiedName * string) list }

    /// A bounded, alias-scoped left-deep JOIN proof for distinct and repeated relations.
    /// No synthetic relation ID
    /// escapes into SqlCatalogViewSourceBinding or DROP dependency metadata.
    let proveGraph
            (proven: (SqlCatalogQualifiedName * string * SqlCatalogColumn list) list)
            (joins: ViewJoinEdge list)
            : (ViewInstanceField list *
               (SqlCatalogQualifiedName * string) list * Set<int>) option =
        let nodes = proven |> List.toArray
        if nodes.Length < 2 || joins.Length <> nodes.Length - 1 then None
        else
            let idAt index =
                let id, _, _ = nodes.[index]
                id
            let newField index (col: SqlCatalogColumn) =
                { Output = col
                  SourceIndex = index
                  PhysicalName = col.Name
                  Lineage = [idAt index, col.Name] }
            let extend (field: ViewInstanceField) =
                { field with
                    Output = SqlCatalogColumn(
                        field.Output.Name, field.Output.TypeName, true) }
            let _, _, firstCols = nodes.[0]
            let mutable visible = firstCols |> List.map (newField 0)
            let mutable nullableIndices: Set<int> = Set.empty
            let dependencies = ResizeArray<SqlCatalogQualifiedName * string>()
            let mutable complete = true
            for edgeIndex in 0 .. joins.Length - 1 do
                RewriteResourceBudget.checkpoint ()
                if complete then
                    let rightIndex = edgeIndex + 1
                    let _, _, rightCols = nodes.[rightIndex]
                    let incoming = rightCols |> List.map (newField rightIndex)
                    let edge = joins.[edgeIndex]
                    let extendLeft =
                        edge.Kind = RightOuterJoin || edge.Kind = FullOuterJoin
                    let extendRight =
                        edge.Kind = LeftOuterJoin || edge.Kind = FullOuterJoin
                    let withNullable apply fields =
                        if apply then fields |> List.map extend else fields
                    let next:
                        (ViewInstanceField list *
                         (SqlCatalogQualifiedName * string) list) option =
                        match edge.Condition with
                        | UsingKeys keys ->
                            if (keys |> List.distinct |> List.length) <> keys.Length
                            then None
                            else
                                let keyProof key =
                                    RewriteResourceBudget.checkpoint ()
                                    let find fields =
                                        fields |> List.filter (fun field ->
                                            String.Equals(field.Output.Name, key,
                                                          StringComparison.Ordinal))
                                    match find visible, find incoming with
                                    | [left], [right] when
                                        String.Equals(left.Output.TypeName,
                                                      right.Output.TypeName,
                                                      StringComparison.Ordinal) ->
                                        let selected, nullable =
                                            match edge.Kind with
                                            | InnerJoin | LeftOuterJoin ->
                                                left, left.Output.Nullable
                                            | RightOuterJoin ->
                                                right, right.Output.Nullable
                                            | FullOuterJoin ->
                                                left,
                                                (left.Output.Nullable
                                                 || right.Output.Nullable)
                                        Some {
                                            Output = SqlCatalogColumn(
                                                key, selected.Output.TypeName, nullable)
                                            SourceIndex = selected.SourceIndex
                                            PhysicalName = selected.PhysicalName
                                            Lineage = left.Lineage @ right.Lineage }
                                    | _ -> None
                                let keysProven = keys |> List.map keyProof
                                if keysProven |> List.exists Option.isNone then None
                                else
                                    let merged = keysProven |> List.choose id
                                    let keyNames = keys |> Set.ofList
                                    let nonKey (field: ViewInstanceField) =
                                        not (Set.contains field.Output.Name keyNames)
                                    Some(merged
                                         @ (visible |> List.filter nonKey
                                            |> withNullable extendLeft)
                                         @ (incoming |> List.filter nonKey
                                            |> withNullable extendRight),
                                         merged |> List.collect (fun f -> f.Lineage))
                        | OnEquality _ | OnBoolean _ ->
                            let comparisons = viewOnCriteriaLeaves edge.Condition
                            let bind (operand: ViewPredicateColumn) =
                                match operand.Qualifier with
                                | None ->
                                    let hits =
                                        (visible |> List.map (fun f -> PriorStage, f))
                                        @ (incoming |> List.map (fun f ->
                                            IntroducedSource, f))
                                        |> List.filter (fun (_, f) ->
                                            String.Equals(f.Output.Name,
                                                          operand.SourceColumn,
                                                          StringComparison.Ordinal))
                                    match hits with
                                    | [side, field] ->
                                        Some {
                                            Side = side
                                            TypeName = field.Output.TypeName
                                            Lineage = field.Lineage }
                                    | _ -> None
                                | Some alias ->
                                    let matches =
                                        nodes |> Array.mapi (fun index (_, nodeAlias, cols) ->
                                            if index > rightIndex
                                               || not (String.Equals(
                                                   nodeAlias, alias,
                                                   StringComparison.Ordinal))
                                            then []
                                            else
                                                cols |> List.filter (fun col ->
                                                    String.Equals(col.Name,
                                                                  operand.SourceColumn,
                                                                  StringComparison.Ordinal))
                                                |> List.map (fun col -> index, col))
                                        |> Array.toList |> List.concat
                                    match matches with
                                    | [index, col] ->
                                        Some {
                                            Side =
                                                if index = rightIndex
                                                then IntroducedSource
                                                else PriorStage
                                            TypeName = col.TypeName
                                            Lineage = [idAt index, col.Name] }
                                    | _ -> None
                            let proofs =
                                comparisons |> List.map (fun (left, op, right) ->
                                    RewriteResourceBudget.checkpoint ()
                                    match bind left, bind right with
                                    | Some a, Some b
                                        when String.Equals(a.TypeName, b.TypeName,
                                                           StringComparison.Ordinal)
                                             && provenOnComparison op a.TypeName ->
                                        Some(a.Lineage @ b.Lineage)
                                    | _ -> None)
                            let fullJoinAnchor =
                                edge.Kind <> FullOuterJoin
                                || hasFullJoinEquiAnchor edge.Condition (fun left right ->
                                    match bind left, bind right with
                                    | Some a, Some b ->
                                        a.Side <> b.Side
                                        && String.Equals(a.TypeName, b.TypeName,
                                                         StringComparison.Ordinal)
                                        && provenOnComparison OrdinaryInequality a.TypeName
                                    | _ -> false)
                            if proofs.IsEmpty
                               || (proofs |> List.exists Option.isNone)
                               || not fullJoinAnchor then None
                            else
                                Some((visible |> withNullable extendLeft)
                                     @ (incoming |> withNullable extendRight),
                                     proofs |> List.choose id |> List.concat)
                    match next with
                    | None -> complete <- false
                    | Some(fields, refs) ->
                        visible <- fields
                        for reference in refs do dependencies.Add(reference)
                        match edge.Kind with
                        | InnerJoin -> ()
                        | LeftOuterJoin ->
                            nullableIndices <- Set.add rightIndex nullableIndices
                        | RightOuterJoin ->
                            for i in 0 .. edgeIndex do
                                nullableIndices <- Set.add i nullableIndices
                        | FullOuterJoin ->
                            for i in 0 .. rightIndex do
                                nullableIndices <- Set.add i nullableIndices
            if complete then
                Some(visible, dependencies |> Seq.toList, nullableIndices)
            else None

