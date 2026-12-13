namespace HsSqlAgent.SqlCore.Rewrite

open System
open System.Collections.Generic
open HsSqlAgent.SqlCore.Core.Compilation
open HsSqlAgent.SqlCore.Core.Pipeline
open HsSqlAgent.SqlCore.Enums
open HsSqlAgent.SqlCore.Models
open HsSqlAgent.SqlCore.Rewrite.CoreModel

/// Provider-local mutation cardinality and physical target proofs; never an authorization grant.
module internal RewriteDmlCardinalityProof =

    /// Prove at most one row through a bound, nonrecursive CTE chain.
    /// Preserve provider-specific name identity and shape restrictions.
    let singletonCteSource provider (ctes: Cte list) (sources: TableSource list) =
        match provider with
        | SqlAgentToolType.Sqlite
        | SqlAgentToolType.MsSqlServer ->
            let sqlite = provider = SqlAgentToolType.Sqlite
            let key (name: IdentifierPart) =
                if sqlite then name.Value.ToUpperInvariant() else name.Value
            let comparer =
                if sqlite then StringComparer.Ordinal else StringComparer.OrdinalIgnoreCase
            let singleton = HashSet<string>(comparer)
            let seen = HashSet<string>(comparer)
            let mutable uniqueNames = true
            let isProvenSource = function
                | CteTable(identifier, _) ->
                    match Identifier.parts identifier with
                    | [ name ] -> singleton.Contains(key name)
                    | _ -> false
                | NamedTable _ | DerivedTable _ | LateralDerivedTable _ -> false

            for cte in ctes do
                RewriteResourceBudget.checkpoint ()
                let name = key cte.Name
                if not (seen.Add name) then uniqueNames <- false
                let query = cte.Query
                if not cte.RecursiveScope
                   && query.SetOperations.IsEmpty
                   && query.Head.Ctes.IsEmpty
                   && query.Head.Joins.IsEmpty
                   && (sqlite || (query.Head.GroupBy.IsEmpty
                                  && query.Head.Having.IsNone
                                  && not query.FetchWithTies))
                   && (query.Head.From.IsNone
                       || Option.exists isProvenSource query.Head.From) then
                    singleton.Add name |> ignore
                else
                    // An unproven declaration must never reuse an earlier proof.
                    singleton.Remove name |> ignore

            uniqueNames
            && (match sources with
                | [ source ] -> isProvenSource source
                | _ -> false)
        | _ -> false

    /// A live physical unique source INT and live target INT prove one source
    /// row per target only for this closed, nonmultiplying CTE path. A caller
    /// catalog alone is never evidence; the DB-minted object is rechecked in
    /// the host's actual transaction before the approved write.
    let private sqlServerLiveIntCteProofCore
        (proof: SqlServerCteUniqueKeyAssurance)
        (sourceProfile: SqlProviderCapabilityProfile | null)
        (targetProfile: SqlProviderCapabilityProfile | null)
        (snapshot: SqlSchemaSnapshot | null)
        (ctes: Cte list) (target: Identifier) (targetAlias: IdentifierPart option)
        (sources: TableSource list) (predicate: Expr option) =

        let same (left: string) (right: string) =
            StringComparer.Ordinal.Equals(left, right)
        let versioned (profile: SqlProviderCapabilityProfile | null) =
            not (isNull profile)
            && (nonNull profile).Provider = SqlAgentToolType.MsSqlServer
            && not (isNull (nonNull profile).ServerVersion)
            && (nonNull (nonNull profile).ServerVersion).CompareTo(Version(9, 0)) >= 0
        let qualified (identifier: Identifier) (physical: string) =
            match Identifier.parts identifier, physical.Split('.') with
            | [schema; table], [|expectedSchema; expectedTable|] ->
                same schema.Value expectedSchema && same table.Value expectedTable
            | _ -> false
        let isColumn field qualifier column =
            match Expr.unspan field with
            | Column identifier
            | BoundColumn(identifier, ColumnBinding.LocalRowSource) ->
                match Identifier.parts identifier with
                | [owner; memberName] ->
                    same owner.Value qualifier && same memberName.Value column
                | _ -> false
            | _ -> false
        let isTargetKey field (physical: string) column =
            match Expr.unspan field, physical.Split('.') with
            | Column identifier, [|schema; table|]
            | BoundColumn(identifier, ColumnBinding.LocalRowSource), [|schema; table|] ->
                match Identifier.parts identifier with
                | [s; t; k] ->
                    same s.Value schema && same t.Value table && same k.Value column
                | _ -> false
            | _ -> false
        let simpleColumn field inputName inputQualifier =
            match Expr.unspan field with
            | Column identifier
            | BoundColumn(identifier, ColumnBinding.LocalRowSource) ->
                match Identifier.parts identifier with
                | [column] -> same column.Value inputName
                | [owner; column] ->
                    same owner.Value inputQualifier && same column.Value inputName
                | _ -> false
            | _ -> false
        // A derived SELECT without FROM, predicates, set branches or
        // aggregates and with one literal item is exactly one row.
        // CROSS preserves cardinality, and INNER/LEFT with a literal
        // equality cannot multiply any physical-source row. Only these
        // closed syntactic cases are eligible for the live INT-key path;
        // a physical join needs its own separate catalog proof.
        let singletonDerived (query: Query) =
            let head = query.Head
            query.SetOperations.IsEmpty
            && query.OrderBy.IsEmpty
            && query.Limit.IsNone && query.Offset.IsNone
            && query.FetchPercent.IsNone && not query.FetchWithTies
            && head.Ctes.IsEmpty && head.From.IsNone
            && head.Joins.IsEmpty && head.Where.IsNone
            && head.GroupBy.IsEmpty && head.Having.IsNone
            && head.DistinctMode = SelectDistinct.AllRows
            && (match head.Projection with
                | [{ Expression = expr; Alias = Some _ }] ->
                    match Expr.unspan expr with
                    | Literal _ -> true
                    | _ -> false
                | _ -> false)
        let singletonJoin = function
            | CrossJoin(DerivedTable(query, _)) ->
                singletonDerived query
            | OnJoin((OnJoinKind.Inner | OnJoinKind.Left),
                     DerivedTable(query, _), predicate) ->
                singletonDerived query
                && (match Expr.unspan predicate with
                    | Binary(BinaryOperator.Equal, left, right) ->
                        match Expr.unspan left, Expr.unspan right with
                        | Literal _, Literal _ -> true
                        | _ -> false
                    | _ -> false)
            | _ -> false
        let provenPhysicalSelfJoin (head: Select) join =
            match head.From, join with
            | Some(NamedTable(physical, Some leftAlias)),
              OnJoin((OnJoinKind.Inner | OnJoinKind.Left),
                     NamedTable(otherPhysical, Some rightAlias), predicate)
                when qualified physical proof.SourceTable
                     && qualified otherPhysical proof.SourceTable
                     && not (same leftAlias.Value rightAlias.Value) ->
                let keys = proof.SourceKeyColumns |> Seq.toArray
                let seen = Array.create keys.Length false
                let pending = ResizeArray<Expr>()
                pending.Add predicate
                let mutable duplicate = false
                while pending.Count > 0 && not duplicate do
                    RewriteResourceBudget.checkpoint ()
                    let last = pending.Count - 1
                    let node = pending.[last]
                    pending.RemoveAt(last)
                    match Expr.unspan node with
                    | Binary(BinaryOperator.And, left, right) ->
                        pending.Add right
                        pending.Add left
                    | Binary(BinaryOperator.Equal, left, right) ->
                        for i = 0 to keys.Length - 1 do
                            let key = keys.[i]
                            if (isColumn left leftAlias.Value key
                                && isColumn right rightAlias.Value key)
                               || (isColumn right leftAlias.Value key
                                   && isColumn left rightAlias.Value key) then
                                if seen.[i] then duplicate <- true
                                else seen.[i] <- true
                    | _ -> ()
                not duplicate && (seen |> Array.forall id)
            | _ -> false
        let provenDistinctPhysicalJoin (head: Select) join =
            // The source keeps its own ordered unique key; every equality
            // also targets one component of a *different*, independently
            // attested unique index. The secondary proof is inseparable
            // from the transaction-bound primary token.
            match head.From, join with
            | Some(NamedTable(physical, Some leftAlias)),
              OnJoin((OnJoinKind.Inner | OnJoinKind.Left),
                     NamedTable(joinedPhysical, Some rightAlias), predicate)
                when not (isNull proof.JoinedSourceTable)
                     && qualified physical proof.SourceTable
                     && qualified joinedPhysical (nonNull proof.JoinedSourceTable)
                     && not (same leftAlias.Value rightAlias.Value)
                     && proof.JoinedSourceKeyColumns.Count = proof.SourceKeyColumns.Count ->
                let primary = proof.SourceKeyColumns |> Seq.toArray
                let secondary = proof.JoinedSourceKeyColumns |> Seq.toArray
                let seen = Array.create primary.Length false
                let pending = ResizeArray<Expr>()
                pending.Add predicate
                let mutable duplicate = false
                while pending.Count > 0 && not duplicate do
                    RewriteResourceBudget.checkpoint ()
                    let last = pending.Count - 1
                    let node = pending.[last]
                    pending.RemoveAt(last)
                    match Expr.unspan node with
                    | Binary(BinaryOperator.And, left, right) ->
                        pending.Add left
                        pending.Add right
                    | Binary(BinaryOperator.Equal, left, right) ->
                        for i = 0 to primary.Length - 1 do
                            if (isColumn left leftAlias.Value primary.[i]
                                && isColumn right rightAlias.Value secondary.[i])
                               || (isColumn right leftAlias.Value primary.[i]
                                   && isColumn left rightAlias.Value secondary.[i]) then
                                if seen.[i] then duplicate <- true
                                else seen.[i] <- true
                    | _ -> ()
                not duplicate && (seen |> Array.forall id)
            | _ -> false
        // A correlated EXISTS/NOT EXISTS is a Boolean filter, never a
        // row source. In this first executable subset, it can read only
        // the SAME physically attested table and must correlate by every
        // key ordinal using direct ordinary AND-connected equality.
        // Any extra subquery predicate is a direct inner column/literal
        // equality, never a computed expression or volatile source.
        let provenCorrelatedExists (outerAlias: string) (query: Query) =
            let outerKey field name =
                match Expr.unspan field with
                | Column identifier
                | BoundColumn(identifier, ColumnBinding.OuterRowSource) ->
                    match Identifier.parts identifier with
                    | [owner; column] ->
                        same owner.Value outerAlias && same column.Value name
                    | _ -> false
                | _ -> false
            let inner = query.Head
            match inner.From with
            | Some(NamedTable(physical, Some innerAlias))
                when qualified physical proof.SourceTable
                     && not (same outerAlias innerAlias.Value)
                     && query.SetOperations.IsEmpty
                     && query.OrderBy.IsEmpty
                     && query.Limit.IsNone && query.Offset.IsNone
                     && query.FetchPercent.IsNone && not query.FetchWithTies
                     && inner.Ctes.IsEmpty && inner.Joins.IsEmpty
                     && inner.GroupBy.IsEmpty && inner.Having.IsNone
                     && inner.DistinctMode = SelectDistinct.AllRows
                     && (match inner.Projection with
                         | [{ Expression = projected }] ->
                             match Expr.unspan projected with
                             | Literal _ -> true
                             | _ -> false
                         | _ -> false) ->
                let keys = proof.SourceKeyColumns |> Seq.toArray
                let proven = Array.create keys.Length false
                let pending = ResizeArray<Expr>()
                inner.Where |> Option.iter pending.Add
                let mutable valid = inner.Where.IsSome
                let mutable work = 256
                while valid && pending.Count > 0 do
                    RewriteResourceBudget.checkpoint ()
                    work <- work - 1
                    if work < 0 then valid <- false
                    else
                        let at = pending.Count - 1
                        let node = pending.[at]
                        pending.RemoveAt(at)
                        match Expr.unspan node with
                        | Binary(BinaryOperator.And, l, r) ->
                            pending.Add l
                            pending.Add r
                        | Binary(BinaryOperator.Equal, l, r) ->
                            let mutable matched = false
                            for i = 0 to keys.Length - 1 do
                                if (isColumn l innerAlias.Value keys.[i]
                                    && outerKey r keys.[i])
                                   || (isColumn r innerAlias.Value keys.[i]
                                       && outerKey l keys.[i]) then
                                    if proven.[i] then valid <- false
                                    else proven.[i] <- true
                                    matched <- true
                            if not matched then
                                match Expr.unspan l, Expr.unspan r with
                                | (Literal _, (Column _ | BoundColumn _))
                                | ((Column _ | BoundColumn _), Literal _) ->
                                    let field =
                                        match Expr.unspan l with
                                        | Literal _ -> r
                                        | _ -> l
                                    match Expr.unspan field with
                                    | Column id
                                    | BoundColumn(id, ColumnBinding.LocalRowSource) ->
                                        match Identifier.parts id with
                                        | [a; _] when same a.Value innerAlias.Value -> ()
                                        | _ -> valid <- false
                                    | _ -> valid <- false
                                | _ -> valid <- false
                        | _ -> valid <- false
                valid && (proven |> Array.forall id)
            | _ -> false
        let validCteFilter index (head: Select) =
            match head.Where with
            | None -> true
            | Some expression ->
                let rootAlias =
                    match head.From with
                    | Some(NamedTable(name, Some alias))
                        when index = 0 && qualified name proof.SourceTable ->
                            Some alias.Value
                    | _ -> None
                match Expr.unspan expression, rootAlias with
                | Exists(query, _), Some alias ->
                    provenCorrelatedExists alias query
                | Unary(UnaryOperator.Not, nested), Some alias ->
                    match Expr.unspan nested with
                    | Exists(query, _) -> provenCorrelatedExists alias query
                    | _ ->
                        // Ordinary NOT on a query-free predicate was already
                        // supported; don't accidentally regress its grammar.
                        not (RewriteAstTraversal.exists true (function
                            | Exists _ | InSubquery _ | ScalarSubquery _ -> true
                            | _ -> false) expression)
                | _ ->
                    // Do not let nested subqueries hide in OR, CASE or a
                    // derived value and borrow a source-key proof.
                    not (RewriteAstTraversal.exists true (function
                        | Exists _ | InSubquery _ | ScalarSubquery _ -> true
                        | _ -> false) expression)
        // G11: the live-proof gate retains its OWN exact physical-key
        // reconstruction, independent of generic mutation cardinality
        // and Host metadata discovery. A single non-lateral derived table
        // may only rename direct columns of the attested physical source.
        // The complete key tuple must retain the original index ordinal;
        // never mint authority from display aliases or the Virtual Catalog.
        // This is the execution-admission proof, independent of the
        // static mutation cardinality and Host physical index discovery.
        // Every layer preserves the *ordered* attested key columns, with
        // direct references only and no alias/input ambiguity.
        // One exact, order-preserving mapping for both derived and CTE
        // projections. A declared CTE alias list is an explicit rename,
        // not independent evidence of physical UNIQUE-key identity.
        let projectDerivedKeys (keys: string list) qualifier (items: SelectItem list)
                               (aliases: IdentifierPart list) =
            if (not aliases.IsEmpty && aliases.Length <> items.Length)
               || items.Length < keys.Length || items.Length > 32 then None
            else
                let columns =
                    items
                    |> List.mapi (fun index item ->
                        let input =
                            match Expr.unspan item.Expression with
                            | Column identifier
                            | BoundColumn(identifier, ColumnBinding.LocalRowSource) ->
                                match Identifier.parts identifier with
                                | [column] -> Some column.Value
                                | [owner; column] when same owner.Value qualifier ->
                                    Some column.Value
                                | _ -> None
                            | _ -> None
                        input |> Option.map (fun name ->
                            let output =
                                if aliases.IsEmpty then
                                    defaultArg (item.Alias |> Option.map (fun a -> a.Value)) name
                                else aliases.[index].Value
                            name, output))
                if columns |> List.exists Option.isNone then None
                else
                    let mapping = columns |> List.choose id
                    let inputs = mapping |> List.map fst
                    let outputs = mapping |> List.map snd
                    if (inputs |> List.distinct |> List.length) <> mapping.Length
                       || (outputs |> List.distinct |> List.length) <> mapping.Length then None
                    else
                        let selected =
                            keys
                            |> List.map (fun key ->
                                mapping
                                |> List.mapi (fun ordinal (name, output) ->
                                    if same name key then Some(ordinal, output) else None)
                                |> List.choose id)
                        if selected |> List.exists (fun matches -> matches.Length <> 1) then None
                        else
                            let ordered = selected |> List.collect id
                            if ordered |> List.pairwise
                               |> List.forall (fun ((before, _), (after, _)) -> before < after) then
                                Some(ordered |> List.map snd)
                            else None
        let rec derivedKeyChain depth (derived: Query) =
            let head = derived.Head
            if depth > 3 || not derived.SetOperations.IsEmpty
               || not derived.OrderBy.IsEmpty
               || derived.Limit.IsSome || derived.Offset.IsSome
               || derived.FetchPercent.IsSome || derived.FetchWithTies
               || not head.Ctes.IsEmpty || not head.Joins.IsEmpty
               || head.Where.IsSome || not head.GroupBy.IsEmpty
               || head.Having.IsSome
               || head.DistinctMode <> SelectDistinct.AllRows then None
            else
                let source =
                    match head.From with
                    | Some(NamedTable(physical, physicalAlias))
                        when qualified physical proof.SourceTable ->
                        let qualifier =
                            match physicalAlias, Identifier.parts physical with
                            | Some alias, _ -> alias.Value
                            | None, [_; table] -> table.Value
                            | _ -> ""
                        Some(proof.SourceKeyColumns |> Seq.toList, qualifier)
                    | Some(DerivedTable(nested, nestedAlias)) when depth < 3 ->
                        derivedKeyChain (depth + 1) nested
                        |> Option.map (fun keys -> keys, nestedAlias.Value)
                    | _ -> None
                source
                |> Option.bind (fun (keys, qualifier) ->
                    projectDerivedKeys keys qualifier head.Projection [])
        let provenDirectDerivedKeys (derived: Query) = derivedKeyChain 1 derived

        // M06: two independently read, directly projected instances of ONE
        // physical UNIQUE table may reconverge only through exact full-key
        // INNER equalities. This admission proof is independent of both the
        // static cardinality model and Host live sys.index_columns discovery.
        let proveDiamond () =
            let sourceKeys = proof.SourceKeyColumns |> Seq.toList
            // Independent execution gate: both branch filters must be
            // exactly a correlated EXISTS/NOT EXISTS over the same proven
            // physical source and complete ordinal UNIQUE key. Non-EXISTS
            // filters are deliberately not included in this capability.
            let validBranchFilter (head: Select) =
                match head.Where with
                | None -> true
                | Some predicate ->
                    match head.From with
                    | Some(NamedTable(physical, Some alias))
                        when qualified physical proof.SourceTable ->
                        match Expr.unspan predicate with
                        | Exists(query, _) ->
                            provenCorrelatedExists alias.Value query
                        | Unary(UnaryOperator.Not, inner) ->
                            match Expr.unspan inner with
                            | Exists(query, _) ->
                                provenCorrelatedExists alias.Value query
                            | _ -> false
                        | _ -> false
                    | _ -> false
            if ctes.Length <> 3 || sourceKeys.Length <> 2 then None
            else
                let branch (cte: Cte) =
                    let query = cte.Query
                    let head = query.Head
                    if cte.RecursiveScope || not cte.ColumnAliases.IsEmpty
                       || not query.SetOperations.IsEmpty || not query.OrderBy.IsEmpty
                       || query.Limit.IsSome || query.Offset.IsSome
                       || query.FetchPercent.IsSome || query.FetchWithTies
                       || not head.Ctes.IsEmpty || not head.Joins.IsEmpty
                       || not (validBranchFilter head)
                       || not head.GroupBy.IsEmpty
                       || head.Having.IsSome
                       || head.DistinctMode <> SelectDistinct.AllRows
                       || head.Projection.Length < sourceKeys.Length
                       || head.Projection.Length > 32 then None
                    else
                        match head.From with
                        | Some(NamedTable(physical, alias))
                            when qualified physical proof.SourceTable ->
                            let owner =
                                match alias, Identifier.parts physical with
                                | Some value, _ -> value.Value
                                | None, [_; table] -> table.Value
                                | _ -> ""
                            // Reuse the closed direct projection mapper:
                            // all payload columns must also be direct,
                            // unambiguous and input-injective. Only the
                            // full ordered physical key becomes authority.
                            projectDerivedKeys sourceKeys owner head.Projection []
                        | _ -> None
                let left = ctes.[0]
                let right = ctes.[1]
                let combined = ctes.[2]
                let query = combined.Query
                let head = query.Head
                match branch left, branch right with
                | Some leftKeys, Some rightKeys
                    when not (same left.Name.Value right.Name.Value)
                         && not (same left.Name.Value combined.Name.Value)
                         && not (same right.Name.Value combined.Name.Value)
                         && not combined.RecursiveScope
                         && combined.ColumnAliases.IsEmpty
                         && query.SetOperations.IsEmpty && query.OrderBy.IsEmpty
                         && query.Limit.IsNone && query.Offset.IsNone
                         && query.FetchPercent.IsNone && not query.FetchWithTies
                         && head.Ctes.IsEmpty && head.Where.IsNone
                         && head.GroupBy.IsEmpty && head.Having.IsNone
                         && head.DistinctMode = SelectDistinct.AllRows
                         && head.Projection.Length >= sourceKeys.Length
                         && head.Projection.Length <= 32 ->
                    match head.From, head.Joins with
                    | Some(CteTable(leftRef, Some leftAlias)),
                      [OnJoin(OnJoinKind.Inner,
                              CteTable(rightRef, Some rightAlias), joinPredicate)]
                        when (match Identifier.parts leftRef, Identifier.parts rightRef with
                              | [l], [r] ->
                                  same l.Value left.Name.Value
                                  && same r.Value right.Name.Value
                              | _ -> false)
                             && not (same leftAlias.Value rightAlias.Value) ->
                        let equal index expr =
                            match Expr.unspan expr with
                            | Binary(BinaryOperator.Equal, l, r) ->
                                (isColumn l leftAlias.Value leftKeys.[index]
                                 && isColumn r rightAlias.Value rightKeys.[index])
                                || (isColumn r leftAlias.Value leftKeys.[index]
                                    && isColumn l rightAlias.Value rightKeys.[index])
                            | _ -> false
                        let completeJoin =
                            match Expr.unspan joinPredicate with
                            | Binary(BinaryOperator.And, first, second) ->
                                (equal 0 first && equal 1 second)
                                || (equal 1 first && equal 0 second)
                            | _ -> false
                        // The merge can carry a payload from the left
                        // branch but may not compute, duplicate or shadow
                        // any original physical key.
                        if completeJoin then
                            projectDerivedKeys leftKeys leftAlias.Value head.Projection []
                        else None
                    | _ -> None
                | _ -> None

        if proof.TargetKeyColumns.Count = 0
           || proof.TargetKeyColumns.Count <> proof.SourceKeyColumns.Count
           || proof.SourceKeyColumns.Count > 2
           || not (versioned sourceProfile) || not (versioned targetProfile)
           || (not (isNull snapshot)
               && ((nonNull snapshot).Provider <> SqlAgentToolType.MsSqlServer
                   || not (same (nonNull snapshot).Sha256 proof.SchemaSha256)))
           || not (qualified target proof.TargetTable)
           || targetAlias.IsSome
           || ctes.IsEmpty || ctes.Length > 3 then false
        else
            match sources with
            | [CteTable(cteIdentifier, outerAlias)]
            | [CteTable(cteIdentifier, outerAlias); NamedTable(_, _)] ->
                // Native two-source SQL Server DML: never borrow the CTE's
                // physical UNIQUE proof for the distinct second relation.
                // The independent physical index token must name and bind
                // the exact additional FROM source before checking edges.
                let outerSecond =
                    match sources with
                    | [_] -> Some None
                    | [_; NamedTable(physical, Some alias)]
                        when not (isNull proof.JoinedSourceTable)
                             && qualified physical (nonNull proof.JoinedSourceTable)
                             && not (same (nonNull proof.JoinedSourceTable) proof.SourceTable)
                             && not (same (nonNull proof.JoinedSourceTable) proof.TargetTable)
                             && proof.JoinedSourceKeyColumns.Count = proof.SourceKeyColumns.Count ->
                        Some(Some alias.Value)
                    | _ -> None
                let sourceKeys = proof.SourceKeyColumns |> Seq.toList
                let targetKeys = proof.TargetKeyColumns |> Seq.toArray
                let mutable valid = true
                let mutable lastName = ""
                let mutable lastKeys: string list = []
                let seen = System.Collections.Generic.HashSet<string>(StringComparer.Ordinal)
                // One physical ordered UNIQUE tuple -> at most three single-
                // source CTEs projecting EACH key unchanged in SAME ordinal.
                // This is executable proof, unlike Virtual Catalog evidence.
                for index, cte in ctes |> List.indexed do
                    RewriteResourceBudget.checkpoint ()
                    let query = cte.Query
                    let head = query.Head
                    let input =
                        match head.From, index with
                        | Some(NamedTable(name, alias)), 0
                            when qualified name proof.SourceTable ->
                            Some(sourceKeys,
                                 match alias, Identifier.parts name with
                                 | Some a, _ -> a.Value
                                 | None, [_; table] -> table.Value
                                 | _ -> "")
                        | Some(DerivedTable(query, alias)), 0 ->
                            provenDirectDerivedKeys query
                            |> Option.map (fun keys -> keys, alias.Value)
                        | Some(CteTable(name, alias)), n when n > 0 ->
                            match Identifier.parts name with
                            | [namePart] when same namePart.Value lastName ->
                                Some(lastKeys, match alias with
                                               | Some a -> a.Value
                                               | None -> lastName)
                            | _ -> None
                        | _ -> None
                    let directProjection =
                        input |> Option.bind (fun (keys, qualifier) ->
                            // The same strict key mapping is used by
                            // derived sources, linear CTEs and diamonds.
                            projectDerivedKeys keys qualifier head.Projection cte.ColumnAliases)
                    if not valid
                       || not (seen.Add cte.Name.Value)
                       || cte.RecursiveScope
                       || not query.SetOperations.IsEmpty
                       || not query.OrderBy.IsEmpty
                       || query.Limit.IsSome || query.Offset.IsSome
                       || query.FetchPercent.IsSome || query.FetchWithTies
                       || not head.Ctes.IsEmpty
                       || head.Joins.Length > 1
                       || not (head.Joins |> List.forall (fun join ->
                           singletonJoin join
                           || (index = 0 && (provenPhysicalSelfJoin head join
                                              || provenDistinctPhysicalJoin head join))))
                       || not head.GroupBy.IsEmpty || head.Having.IsSome
                       || not (validCteFilter index head)
                       || head.DistinctMode <> SelectDistinct.AllRows
                       || directProjection.IsNone then
                        valid <- false
                    else
                        lastName <- cte.Name.Value
                        lastKeys <- directProjection.Value
                // A strict diamond is not a linear chain, so run its
                // independent sealed proof only when that legacy path
                // declines. It still shares the mandatory target equality
                // and live metadata/transaction checks below.
                if not valid && ctes.Length = 3 then
                    match proveDiamond () with
                    | Some keys ->
                        valid <- true
                        lastName <- ctes.[2].Name.Value
                        lastKeys <- keys
                    | None -> ()
                let outerNameMatches =
                    match Identifier.parts cteIdentifier with
                    | [name] -> same name.Value lastName
                    | _ -> false
                if not valid || not outerNameMatches
                   || outerSecond.IsNone
                   || List.length lastKeys <> targetKeys.Length then false
                else
                    let qualifier = match outerAlias with
                                    | Some alias -> alias.Value
                                    | None -> lastName
                    let pending = ResizeArray<Expr>()
                    predicate |> Option.iter pending.Add
                    let proven = Array.create targetKeys.Length false
                    let otherProven = Array.create targetKeys.Length false
                    let mutable duplicate = false
                    let mutable safeExtra = true
                    let directSecondColumn field (secondQualifier: string) =
                        match Expr.unspan field with
                        | Column identifier
                        | BoundColumn(identifier, ColumnBinding.LocalRowSource) ->
                            match Identifier.parts identifier with
                            | [owner; _] -> same owner.Value secondQualifier
                            | _ -> false
                        | _ -> false
                    while pending.Count > 0 do
                        RewriteResourceBudget.checkpoint ()
                        let last = pending.Count - 1
                        let node = pending.[last]
                        pending.RemoveAt(last)
                        match Expr.unspan node with
                        | Binary(BinaryOperator.And, left, right) ->
                            pending.Add right
                            pending.Add left
                        | Binary(BinaryOperator.Equal, left, right) ->
                            let mutable matchedKey = false
                            for i = 0 to targetKeys.Length - 1 do
                                if (isTargetKey left proof.TargetTable targetKeys.[i]
                                    && isColumn right qualifier lastKeys.[i])
                                   || (isTargetKey right proof.TargetTable targetKeys.[i]
                                       && isColumn left qualifier lastKeys.[i]) then
                                    matchedKey <- true
                                    if proven.[i] then duplicate <- true
                                    else proven.[i] <- true
                                match outerSecond with
                                | Some(Some secondQualifier) ->
                                    let secondKey = proof.JoinedSourceKeyColumns.[i]
                                    if (isColumn left qualifier lastKeys.[i]
                                        && isColumn right secondQualifier secondKey)
                                       || (isColumn right qualifier lastKeys.[i]
                                           && isColumn left secondQualifier secondKey) then
                                        matchedKey <- true
                                        if otherProven.[i] then duplicate <- true
                                        else otherProven.[i] <- true
                                | _ -> ()
                            // M08's only auxiliary predicate is a direct
                            // column of its independently attested second
                            // source compared to a literal. Reject hidden
                            // subqueries and computed/volatile expressions.
                            match outerSecond with
                            | Some(Some secondQualifier) when not matchedKey ->
                                let literalFilter =
                                    match Expr.unspan left, Expr.unspan right with
                                    | Literal _, _ ->
                                        directSecondColumn right secondQualifier
                                    | _, Literal _ ->
                                        directSecondColumn left secondQualifier
                                    | _ -> false
                                if not literalFilter then safeExtra <- false
                            | _ -> ()
                        | _ ->
                            match outerSecond with
                            | Some(Some _) -> safeExtra <- false
                            | _ -> ()
                    safeExtra && not duplicate && (proven |> Array.forall id)
                    && (match outerSecond with
                        | Some None -> true
                        | Some(Some _) -> otherProven |> Array.forall id
                        | None -> false)
            | _ -> false

    /// Public CLR mutation statements may be constructed without the native
    let sqlServerLiveIntCteProof
        (proof: SqlServerCteUniqueKeyAssurance | null) sourceProfile targetProfile snapshot
        ctes target targetAlias sources predicate =
        match proof with
        | null -> false
        | proof ->
            sqlServerLiveIntCteProofCore proof sourceProfile targetProfile snapshot
                ctes target targetAlias sources predicate

    /// Parser. Never trust an unqualified CTE name as the physical UPDATE/
    /// DELETE write target: SQL Server permits writes through updatable CTEs,
    /// which would bypass the verified physical table identity allowlist.
    let requireSqlServerPhysicalCteTarget (ctes: Cte list) target =
        match Identifier.parts target with
        | [ part ] when ctes |> List.exists (fun cte ->
            StringComparer.OrdinalIgnoreCase.Equals(part.Value, cte.Name.Value)) ->
            raise (SqlCompilationException(
                "SQL Server CTE name is not a verified physical mutation target; CTE-target writes require separate catalog lineage proof."))
        | _ -> ()

    /// A caller-declared Catalog is NOT a runtime key assurance. Only a
    /// separate, metadata-verified, schema-bound proof may permit this one
    /// physical-source native SQLite UPDATE FROM shape.
    let private sqliteLivePkUpdateFromProofCore
            (assurance: SqliteUpdateFromKeyAssurance)
            (snapshot: SqlSchemaSnapshot)
            (sourceProfile: SqlProviderCapabilityProfile | null)
            (targetProfile: SqlProviderCapabilityProfile | null)
            (update: Update) =

        let same a b = StringComparer.OrdinalIgnoreCase.Equals(a, b)
        let versionProven (profile: SqlProviderCapabilityProfile | null) =
            not (isNull profile)
            && (nonNull profile).Provider = SqlAgentToolType.Sqlite
            && not (isNull (nonNull profile).ServerVersion)
            && (nonNull (nonNull profile).ServerVersion).CompareTo(Version(3, 33, 0)) >= 0

        if snapshot.Provider <> SqlAgentToolType.Sqlite
           || not (StringComparer.Ordinal.Equals(snapshot.Sha256, assurance.SchemaSha256))
           || not (versionProven sourceProfile)
           || not (versionProven targetProfile) then false
        else
            let exactlyOne identifier expected =
                match Identifier.parts identifier with
                | [part] -> same part.Value expected
                | _ -> false
            let keyColumn qualifier key expr =
                match Expr.unspan expr with
                | Column id
                | BoundColumn(id, ColumnBinding.LocalRowSource) ->
                    match Identifier.parts id with
                    | [ table; column ] -> same table.Value qualifier && same column.Value key
                    | _ -> false
                | _ -> false

            match update.TargetAlias, update.From with
            | None, [ NamedTable(name, alias) ]
                when exactlyOne update.Target assurance.TargetTable
                     && exactlyOne name assurance.SourceTable
                     && not (same assurance.TargetTable assurance.SourceTable) ->
                let sourceQualifier =
                    alias |> Option.map (fun x -> x.Value)
                    |> Option.defaultValue assurance.SourceTable
                let matchesKey left right =
                    (keyColumn sourceQualifier assurance.SourcePrimaryKey left
                     && keyColumn assurance.TargetTable assurance.TargetPrimaryKey right)
                    || (keyColumn sourceQualifier assurance.SourcePrimaryKey right
                        && keyColumn assurance.TargetTable assurance.TargetPrimaryKey left)
                let pending = ResizeArray<Expr>()
                update.Where |> Option.iter pending.Add
                let mutable proven = false
                while pending.Count > 0 && not proven do
                    RewriteResourceBudget.checkpoint ()
                    let at = pending.Count - 1
                    let predicate = pending.[at]
                    pending.RemoveAt at
                    match Expr.unspan predicate with
                    | Binary(BinaryOperator.And, left, right) ->
                        pending.Add left
                        pending.Add right
                    | Binary(BinaryOperator.Equal, left, right) when matchesKey left right ->
                        proven <- true
                    | _ -> ()
                proven
            | _ -> false

    let sqliteLivePkUpdateFromProof
        (assurance: SqliteUpdateFromKeyAssurance | null)
        (snapshot: SqlSchemaSnapshot | null) sourceProfile targetProfile update =
        match assurance with
        | null -> false
        | assurance ->
            match snapshot with
            | null -> false
            | snapshot ->
                sqliteLivePkUpdateFromProofCore assurance snapshot sourceProfile targetProfile update

