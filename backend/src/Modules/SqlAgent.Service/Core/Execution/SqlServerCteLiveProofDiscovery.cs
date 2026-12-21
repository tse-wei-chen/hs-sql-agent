using System.Collections.Immutable;
using System.Data;
using System.Data.Common;
using HsSqlCore.Compiler.Core.Compilation;
using HsSqlCore.Compiler.Core.Pipeline;
using HsSqlCore.Compiler.Enums;
using HsSqlCore.Compiler.Models;
using HsSqlCore.Compiler.SqlParsing;

namespace SqlAgent.Service.Core.Execution;

/// <summary>
/// Host-only, opt-in source/target proof discovery over a parsed CLR AST and
/// the already-open provider metadata connection. This does not authorize a
/// mutation: the closed F# compiler independently validates the exact CTE,
/// and commit still requires the transaction-bound live IsCurrent check.
/// </summary>
internal static class SqlServerCteLiveProofDiscovery
{
    private sealed record Candidate(
        string TargetTable, ImmutableArray<string> TargetKeys,
        string SourceTable, ImmutableArray<string> SourceKeys,
        string? JoinedTable, ImmutableArray<string> JoinedKeys);

    internal static SqlPlanValidationContext AttachIfProven(
        DbConnection? metadataConnection,
        SqlDocument parsed,
        S.Statement resolvedMutation,
        SqlAgentToolType provider,
        SqlPlanValidationContext context,
        SqlProviderCapabilityProfile? targetProfile,
        DmlRowIdentityAssurance rowIdentity,
        int maxAffectedRows,
        CancellationToken cancellationToken)
    {
        // A separate metadata connection is never silently created from a
        // string, and no compatibility compiler is allowed to use this gate.
        if (metadataConnection is null
            || provider != SqlAgentToolType.MsSqlServer
            || parsed.SourceDialect != SqlAgentToolType.MsSqlServer
            || context.SqlServerCteUniqueKeyAssurance is not null
            || rowIdentity != DmlRowIdentityAssurance.Strict
            || maxAffectedRows <= 0
            || !HasSqlServer2005Profile(parsed.SourceProfile)
            || !HasSqlServer2005Profile(targetProfile)
            || !TryDescribe(resolvedMutation, out var candidate))
        {
            return context;
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (metadataConnection.State != ConnectionState.Open)
            throw new InvalidOperationException(
                "Automatic SQL Server CTE proof requires the already-open, verified metadata connection.");

        // The proof's snapshot is only a tightly scoped identity/type
        // witness. This never becomes an invented full-table schema snapshot,
        // and never suppresses the ordinary optional live schema verifier.
        // An existing immutable snapshot is validated by F# against the
        // physical unique-key catalog below. Only discover key families
        // when the Host must create the bounded snapshot: do not add
        // redundant metadata round trips to explicit-snapshot callers.
        var snapshot = context.SchemaSnapshot;
        if (snapshot is null)
        {
            var boundedTables = new List<SqlSchemaTable>
            {
                PhysicalKeyTable(metadataConnection, candidate.TargetTable, candidate.TargetKeys),
                PhysicalKeyTable(metadataConnection, candidate.SourceTable, candidate.SourceKeys)
            };
            if (candidate.JoinedTable is not null)
                boundedTables.Add(PhysicalKeyTable(
                    metadataConnection, candidate.JoinedTable, candidate.JoinedKeys));
            snapshot = new SqlSchemaSnapshot(
                SqlAgentToolType.MsSqlServer,
                "host-discovered-sqlserver-cte-exact-key-v3", boundedTables);
        }

        // This is the ONLY authority minting operation. It independently
        // verifies both physical, per-ordinal exact integer or fixed-decimal
        // precision/scale types and every key of the enabled, unfiltered
        // source UNIQUE index in the real SQL Server sys catalog.
        // Unsupported or invisible metadata throws: never downgrade to a
        // compile-time Catalog guess.
        var proof = candidate.JoinedTable is not null
            ? SqlServerCteUniqueKeyAssurance.VerifyLiveForKeyPreservingJoin(
                metadataConnection, snapshot, candidate.TargetTable, candidate.TargetKeys.ToArray(),
                candidate.SourceTable, candidate.SourceKeys.ToArray(),
                candidate.JoinedTable, candidate.JoinedKeys.ToArray())
            : candidate.SourceKeys.Length == 1
                ? SqlServerCteUniqueKeyAssurance.VerifyLiveForJoinedMutation(
                    metadataConnection, snapshot, candidate.TargetTable, candidate.TargetKeys[0],
                    candidate.SourceTable, candidate.SourceKeys[0])
                : SqlServerCteUniqueKeyAssurance.VerifyLiveForJoinedMutation(
                    metadataConnection, snapshot, candidate.TargetTable, candidate.TargetKeys.ToArray(),
                    candidate.SourceTable, candidate.SourceKeys.ToArray());

        cancellationToken.ThrowIfCancellationRequested();
        return context.WithSqlServerCteUniqueKeyAssurance(proof);
    }

    // This query describes the *actual* physical value family of each bounded
    // source/target/JOIN key. It is only a typed snapshot witness; F# still
    // mints authority from the independent complete index/sys.* catalog.
    // Never fabricate Numeric metadata for UNIQUEIDENTIFIER.
    private static SqlSchemaTable PhysicalKeyTable(
        DbConnection connection, string table, ImmutableArray<string> keys)
    {
        var parts = table.Split('.');
        if (parts.Length != 2 || parts.Any(string.IsNullOrWhiteSpace))
            throw new InvalidOperationException(
                "SQL Server physical key discovery requires an exact schema.table.");
        var columns = keys.Select(key =>
        {
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT c.name, typ.name, typ.is_user_defined,
                       typ.user_type_id, typ.system_type_id
                FROM sys.tables t
                JOIN sys.schemas s ON s.schema_id = t.schema_id
                JOIN sys.columns c ON c.object_id = t.object_id
                JOIN sys.types typ ON typ.user_type_id = c.user_type_id
                WHERE s.name = @schema AND t.name = @table AND c.name = @column
                """;
            void Bind(string name, string value)
            {
                var parameter = command.CreateParameter();
                parameter.ParameterName = name;
                parameter.DbType = DbType.String;
                parameter.Value = value;
                command.Parameters.Add(parameter);
            }
            Bind("@schema", parts[0]);
            Bind("@table", parts[1]);
            Bind("@column", key);
            using var reader = command.ExecuteReader();
            if (!reader.Read())
                throw new InvalidOperationException("SQL Server physical key column is unavailable.");
            var foundName = reader.GetString(0);
            var physicalType = reader.GetString(1);
            if (!StringComparer.Ordinal.Equals(foundName, key)
                || reader.GetBoolean(2)
                || reader.GetInt32(3) != reader.GetByte(4))
                throw new InvalidOperationException(
                    "SQL Server physical key has ambiguous name or custom alias type.");
            var kind = physicalType.ToLowerInvariant() switch
            {
                "tinyint" or "smallint" or "int" or "bigint"
                    or "decimal" or "numeric" => SqlSchemaValueKind.Numeric,
                "uniqueidentifier" => SqlSchemaValueKind.Uuid,
                // Declared family is only a snapshot witness. The closed F#
                // physical proof separately requires exact BIN2 collation,
                // built-in type, length and complete UNIQUE-index ordinals.
                "varchar" or "nvarchar" => SqlSchemaValueKind.Text,
                _ => throw new InvalidOperationException(
                    "SQL Server physical key type family is not supported.")
            };
            if (reader.Read())
                throw new InvalidOperationException("SQL Server physical key column is ambiguous.");
            return new SqlSchemaColumn(key, kind);
        }).ToArray();
        return SqlSchemaTable.WithTypes(table, columns);
    }

    private static bool HasSqlServer2005Profile(SqlProviderCapabilityProfile? profile) =>
        profile is not null
        && profile.Provider == SqlAgentToolType.MsSqlServer
        && profile.ServerVersion is not null
        && profile.ServerVersion >= new Version(9, 0);

    // The Host extracts only bounded, direct column lineage. It does not
    // mint executable authority: F# independently proves the ordered key
    // lineage and the real database verifies physical exact typed-key uniqueness.
    private readonly record struct ProjectionLineage(
        string OutputName, string PhysicalColumn, int FirstOrdinal);

    private static bool TryDescribe(S.Statement mutation, out Candidate candidate)
    {
        candidate = null!;
        var (ctes, sources, target, predicate) = mutation switch
        {
            S.Statement.UpdateStatement { Item: { TargetAlias: null } update } =>
                (update.Ctes.ToImmutableArray(), update.From.ToImmutableArray(), update.Target, update.Where?.Value),
            S.Statement.DeleteStatement { Item: { TargetAlias: null } delete } =>
                (delete.Ctes.ToImmutableArray(), delete.Using.ToImmutableArray(), delete.Target, delete.Where?.Value),
            _ => (ImmutableArray<S.Cte>.Empty,
                  ImmutableArray<S.TableSource>.Empty, null!, null!)
        };

        if (target is null
            || ctes.IsDefaultOrEmpty || ctes.Length > 3
            || sources.Length is < 1 or > 2
            || !TryPhysicalTable(target, out var targetTable)
            || sources[0] is not S.TableSource.NamedTable cteReference
            || !TrySingleName(cteReference.Item1, out var referencedName)
            || !TryBuildCteLineage(
                ctes, out var cteName, out var outputs, out var sourceTable,
                out var diamondJoinKeys)
            || !Same(cteName, referencedName)
            || Same(targetTable, sourceTable))
            return false;

        var cteQualifier = cteReference.Item2?.Value.Value ?? cteName;
        // Only mandatory AND-connected ordinary '=' edges contribute.
        // A projected payload may be selected but never substitutes for a
        // missing key equality, implicit cast, or unverifiable index.
        var matched = new List<(ProjectionLineage Source, string Target)>();
        var pending = new Stack<S.Expr>();
        if (predicate is not null) pending.Push(predicate);
        var budget = 256;
        while (pending.Count != 0)
        {
            if (--budget < 0) return false;
            if (pending.Pop().Unwrapped is not S.Expr.Binary binary) continue;
            if (binary.Item1.IsAnd)
            {
                pending.Push(binary.Item3.Unwrapped);
                pending.Push(binary.Item2.Unwrapped);
                continue;
            }
            if (!binary.Item1.IsEqual) continue;
            foreach (var output in outputs)
            {
                if ((TryTargetKey(binary.Item2.Unwrapped, targetTable, out var key)
                     && IsCteKey(binary.Item3.Unwrapped, cteQualifier, output.OutputName))
                    || (TryTargetKey(binary.Item3.Unwrapped, targetTable, out key)
                        && IsCteKey(binary.Item2.Unwrapped, cteQualifier, output.OutputName)))
                {
                    if (matched.Any(m => Same(m.Source.PhysicalColumn, output.PhysicalColumn)
                                         || Same(m.Source.OutputName, output.OutputName)
                                         || Same(m.Target, key)))
                        return false;
                    matched.Add((output, key));
                }
            }
        }

        if (matched.Count is < 1 or > 2) return false;
        // The original physical projection order is preserved in the
        // attested tuple; sys.index_columns.key_ordinal verifies that exact
        // order. Payload positions do not become index components.
        var ordered = matched.OrderBy(m => m.Source.FirstOrdinal).ToArray();
        // A diamond must correlate both source key components to the
        // physical target. The live index proof establishes their identity.
        if (!diamondJoinKeys.IsDefaultOrEmpty
            && (ordered.Length != diamondJoinKeys.Length
                || !ordered.Select(m => m.Source.PhysicalColumn)
                    .SequenceEqual(diamondJoinKeys, StringComparer.Ordinal)))
            return false;
        // The Host's initial shape check cannot choose the key tuple.
        // Once the actual outer target equality establishes its ordered
        // components, independently require the correlated EXISTS filter
        // to contain EXACTLY those physical source keys.
        if (ctes[0].Query is { SetOperations.IsEmpty: true } filteredFirst
            && filteredFirst.Head.From?.Value is S.TableSource.NamedTable filteredRoot
            && filteredRoot.Item2 is not null)
        {
            var semi = filteredFirst.Head.Where?.Value.Unwrapped switch
            {
                S.Expr.Exists e => e,
                S.Expr.Unary u when u.Item1.IsNot
                                 && u.Item2.Unwrapped is S.Expr.Exists e => e,
                _ => null
            };
            if (semi is not null
                && !ProvenCorrelatedKeyExists(
                    semi, filteredRoot.Item2.Value.Value, sourceTable,
                    ordered.Select(m => m.Source.PhysicalColumn).ToArray()))
                return false;
        }
        string? joinedTable = null;
        var joinedKeys = ImmutableArray<string>.Empty;
        if (ctes[0].Query is { SetOperations.IsEmpty: true } first
            && first.Head.From?.Value is S.TableSource.NamedTable physical
            && first.Head.Joins.Any(join => !ProvenSingletonJoin(join)))
        {
            var join = first.Head.Joins[0];
            var rootKeys = ordered.Select(m => m.Source.PhysicalColumn).ToArray();
            if (!ProvenPhysicalSelfJoin(physical, join, sourceTable, rootKeys))
            {
                if (!TryDescribeDistinctPhysicalJoin(
                    physical, join, sourceTable, targetTable, rootKeys,
                    out joinedTable, out joinedKeys))
                    return false;
            }
        }
        // M08 is one additional physical DML FROM/USING relation, not a
        // free cross-product. It must have its own enabled, unfiltered
        // actual UNIQUE index; the source->second full key edges must
        // be mandatory equalities in the same DML predicate.
        if (sources.Length == 2)
        {
            if (joinedTable is not null || ctes[0].Query is not { SetOperations.IsEmpty: true } root
                || root.Head.Joins.Length != 0
                || root.Head.From?.Value is not S.TableSource.NamedTable firstPhysical
                || !TryPhysicalTable(firstPhysical.Item1, out var rootTable)
                || !Same(rootTable, sourceTable)
                || sources[1] is not S.TableSource.NamedTable second
                || second.Item2 is null || !SafeName(second.Item2.Value.Value)
                || Same(second.Item2.Value.Value, cteQualifier)
                || !TryPhysicalTable(second.Item1, out var otherPhysical)
                || Same(otherPhysical, sourceTable)
                || Same(otherPhysical, targetTable))
                return false;

            var otherKeyTuple = new string?[ordered.Length];
            var otherPredicate = new Stack<S.Expr>();
            if (predicate is not null) otherPredicate.Push(predicate);
            var otherBudget = 256;
            while (otherPredicate.Count != 0)
            {
                if (--otherBudget < 0) return false;
                if (otherPredicate.Pop().Unwrapped is not S.Expr.Binary comparison) return false;
                if (comparison.Item1.IsAnd)
                {
                    otherPredicate.Push(comparison.Item3.Unwrapped);
                    otherPredicate.Push(comparison.Item2.Unwrapped);
                    continue;
                }
                if (!comparison.Item1.IsEqual) return false;
                var accepted = false;
                for (var ordinal = 0; ordinal < ordered.Length; ordinal++)
                {
                    var sourceName = ordered[ordinal].Source.OutputName;
                    if ((IsCteKey(comparison.Item2.Unwrapped, cteQualifier, sourceName)
                         && TryAliasKey(comparison.Item3.Unwrapped, second.Item2.Value.Value, out var name))
                        || (IsCteKey(comparison.Item3.Unwrapped, cteQualifier, sourceName)
                            && TryAliasKey(comparison.Item2.Unwrapped, second.Item2.Value.Value, out name)))
                    {
                        if (otherKeyTuple[ordinal] is not null) return false;
                        otherKeyTuple[ordinal] = name;
                        accepted = true;
                    }
                    if ((TryTargetKey(comparison.Item2.Unwrapped, targetTable, out var targetKey)
                         && Same(targetKey, ordered[ordinal].Target)
                         && IsCteKey(comparison.Item3.Unwrapped, cteQualifier, sourceName))
                        || (TryTargetKey(comparison.Item3.Unwrapped, targetTable, out targetKey)
                            && Same(targetKey, ordered[ordinal].Target)
                            && IsCteKey(comparison.Item2.Unwrapped, cteQualifier, sourceName)))
                        accepted = true;
                }
                if (!accepted)
                {
                    // The only additional M08 condition is a direct second-
                    // source column compared with a literal; never execute
                    // hidden subqueries, expressions or unrelated reads
                    // under the attested two-source cardinality token.
                    accepted = (TryAliasKey(comparison.Item2.Unwrapped, second.Item2.Value.Value, out _)
                                && comparison.Item3.Unwrapped is S.Expr.Literal)
                               || (TryAliasKey(comparison.Item3.Unwrapped, second.Item2.Value.Value, out _)
                                   && comparison.Item2.Unwrapped is S.Expr.Literal);
                }
                if (!accepted) return false;
            }
            if (otherKeyTuple.Any(x => x is null)
                || otherKeyTuple.Distinct(StringComparer.Ordinal).Count() != ordered.Length)
                return false;
            joinedTable = otherPhysical;
            joinedKeys = otherKeyTuple.Select(x => x!).ToImmutableArray();
        }
        candidate = new Candidate(targetTable,
            ordered.Select(m => m.Target).ToImmutableArray(),
            sourceTable,
            ordered.Select(m => m.Source.PhysicalColumn).ToImmutableArray(),
            joinedTable, joinedKeys);
        return true;
    }

    /// <summary>
    /// Closed one-to-three-hop CTE projection chain. Extra direct columns
    /// may appear beside the keys, but cannot introduce a join, grouping,
    /// duplicate alias, expression or another physical row source.
    /// Physical column lineage is preserved even when payload is omitted
    /// by a later hop. All output names remain unambiguous.
    /// </summary>
    // Up to three direct derived projections may carry the original physical
    // UNIQUE tuple. The bounded recursion never grants physical authority:
    // sys.index_columns, the F# admission gate and transaction IsCurrent
    // independently prove the actual index and all mandatory equalities.
    private static bool TryDescribeDirectDerived(
        S.TableSource.DerivedTable derived, out string physicalTable,
        out ImmutableArray<ProjectionLineage> outputs) =>
        TryDescribeDirectDerived(derived, 1, out physicalTable, out outputs);

    private static bool TryDescribeDirectDerived(
        S.TableSource.DerivedTable derived, int depth, out string physicalTable,
        out ImmutableArray<ProjectionLineage> outputs)
    {
        physicalTable = "";
        outputs = ImmutableArray<ProjectionLineage>.Empty;
        if (depth > 3 || !SafeName(derived.Item2.Value)
            || derived.Item1 is not { SetOperations.IsEmpty: true } inner
            || inner.Head.Ctes.Length != 0 || inner.Head.Joins.Length != 0
            || inner.Head.Where?.Value is not null || inner.Head.Distinct
            || inner.Head.DistinctOn is not null || inner.Head.GroupBy.Length != 0
            || inner.Head.Having is not null || inner.OrderBy.Length != 0
            || inner.Limit is not null || inner.Offset is not null
            || inner.FetchPercent is not null || inner.FetchWithTies
            || inner.Head.Projection.Length is < 1 or > 32)
            return false;

        var root = inner.Head.From?.Value as S.TableSource.NamedTable;
        var previous = ImmutableArray<ProjectionLineage>.Empty;
        var qualifier = "";
        if (root is not null)
        {
            if (!TryPhysicalTable(root.Item1, out physicalTable)) return false;
        }
        else if (depth < 3 && inner.Head.From?.Value is S.TableSource.DerivedTable nested
                 && TryDescribeDirectDerived(
                     nested, depth + 1, out physicalTable, out previous))
        {
            qualifier = nested.Item2.Value;
        }
        else return false;

        var results = ImmutableArray.CreateBuilder<ProjectionLineage>(inner.Head.Projection.Length);
        var usedOutputs = new HashSet<string>(StringComparer.Ordinal);
        var usedInputs = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (item, ordinal) in inner.Head.Projection.Select((item, ordinal) => (item, ordinal)))
        {
            if (item.Expression.Unwrapped is not S.Expr.Column field) return false;
            string input;
            string physicalColumn;
            int firstOrdinal;
            if (root is not null)
            {
                if (!TryPhysicalKey(field.Item, root, out input)) return false;
                physicalColumn = input;
                firstOrdinal = ordinal;
            }
            else
            {
                var matched = previous.FirstOrDefault(p =>
                    TrySelectedKey(field.Item, p.OutputName, qualifier));
                if (string.IsNullOrEmpty(matched.OutputName)) return false;
                input = matched.OutputName;
                physicalColumn = matched.PhysicalColumn;
                firstOrdinal = matched.FirstOrdinal;
            }
            var alias = item.Alias?.Value.Value ?? input;
            if (!SafeName(alias) || !usedOutputs.Add(alias)
                || !usedInputs.Add(input)) return false;
            results.Add(new ProjectionLineage(alias, physicalColumn, firstOrdinal));
        }
        outputs = results.MoveToImmutable();
        return !outputs.IsDefaultOrEmpty;
    }

    // A real three-node CTE DAG (two physical source branches converging
    // through an INNER JOIN) is separate from the historical linear chain.
    // The Host only discovers candidate physical lineage; the F# admission
    // gate and live sys.index_columns proof remain independent authorities.
    private static bool TryBuildCteLineage(
        ImmutableArray<S.Cte> ctes,
        out string finalCte, out ImmutableArray<ProjectionLineage> outputs,
        out string physicalTable, out ImmutableArray<string> diamondJoinKeys)
    {
        diamondJoinKeys = ImmutableArray<string>.Empty;
        if (TryBuildDirectProjectionChain(ctes, out finalCte, out outputs,
            out physicalTable)) return true;
        return TryBuildDiamond(ctes, out finalCte, out outputs,
            out physicalTable, out diamondJoinKeys);
    }

    private static bool TryBuildDiamond(
        ImmutableArray<S.Cte> ctes,
        out string finalCte, out ImmutableArray<ProjectionLineage> outputs,
        out string physicalTable, out ImmutableArray<string> diamondJoinKeys)
    {
        finalCte = physicalTable = "";
        outputs = ImmutableArray<ProjectionLineage>.Empty;
        diamondJoinKeys = ImmutableArray<string>.Empty;
        if (ctes.Length != 3 || !TrySingleName(ctes[2].Name, out finalCte)
            || !TrySingleName(ctes[0].Name, out var lhsCte)
            || !TrySingleName(ctes[1].Name, out var rhsCte)
            || Same(lhsCte, rhsCte) || Same(lhsCte, finalCte)
            || Same(rhsCte, finalCte) || ctes.Any(c => c.RecursiveScope))
            return false;

        bool Branch(S.Cte cte, out string physical,
            out ImmutableArray<ProjectionLineage> fields)
        {
            physical = "";
            fields = ImmutableArray<ProjectionLineage>.Empty;
            if (cte.Query is not { SetOperations.IsEmpty: true } q
                || q.Head.From?.Value is not S.TableSource.NamedTable table
                || !cte.ColumnAliases.IsEmpty
                || q.Head.Ctes.Length != 0 || q.Head.Joins.Length != 0
                || q.Head.Distinct || q.Head.DistinctOn is not null
                || q.Head.GroupBy.Length != 0 || q.Head.Having is not null
                || q.OrderBy.Length != 0 || q.Limit is not null
                || q.Offset is not null || q.FetchPercent is not null
                || q.FetchWithTies || q.Head.Projection.Length is < 2 or > 32
                || !TryPhysicalTable(table.Item1, out physical)) return false;
            var builder = ImmutableArray.CreateBuilder<ProjectionLineage>(q.Head.Projection.Length);
            var names = new HashSet<string>(StringComparer.Ordinal);
            var sourceFields = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < q.Head.Projection.Length; i++)
            {
                var item = q.Head.Projection[i];
                if (item.Expression.Unwrapped is not S.Expr.Column column
                    || !TryPhysicalKey(column.Item, table, out var field))
                    return false;
                var name = item.Alias?.Value.Value ?? field;
                if (!SafeName(name) || !names.Add(name)
                    || !sourceFields.Add(field)) return false;
                builder.Add(new ProjectionLineage(name, field, i));
            }
            fields = builder.MoveToImmutable();
            return true;
        }

        if (!Branch(ctes[0], out physicalTable, out var lhs)
            || !Branch(ctes[1], out var otherTable, out var rhs)
            || !Same(physicalTable, otherTable)
             || ctes[2].Query is not { SetOperations.IsEmpty: true } merge
            || !ctes[2].ColumnAliases.IsEmpty
            || merge.Head.Ctes.Length != 0
            || merge.Head.From?.Value is not S.TableSource.NamedTable left
            || left.Item2 is null || !SafeName(left.Item2.Value.Value)
            || !TrySingleName(left.Item1, out var leftCte) || !Same(leftCte, lhsCte)
            || merge.Head.Joins.Length != 1)
            return false;
        var join = merge.Head.Joins[0];
        if (join.IsNaturalJoin || join.UsingColumns is not null
            || !join.Kind.IsInner || join.Predicate is null
            || join.Source is not S.TableSource.NamedTable right
            || right.Item2 is null || !SafeName(right.Item2.Value.Value)
            || Same(left.Item2.Value.Value, right.Item2.Value.Value)
            || !TrySingleName(right.Item1, out var rightCte) || !Same(rightCte, rhsCte)
            || merge.Head.Where?.Value is not null || merge.Head.Distinct
            || merge.Head.DistinctOn is not null || merge.Head.GroupBy.Length != 0
            || merge.Head.Having is not null || merge.OrderBy.Length != 0
            || merge.Limit is not null || merge.Offset is not null
            || merge.FetchPercent is not null || merge.FetchWithTies
            || merge.Head.Projection.Length is < 2 or > 32)
            return false;

        // Join edges determine a candidate physical key tuple. The actual
        // table UNIQUE index and target equality must prove EXACTLY that
        // tuple later, so a payload-only join can never authorize a write.
        var comparisons = new Stack<S.Expr>();
        comparisons.Push(join.Predicate.Value);
        var joinFields = new HashSet<string>(StringComparer.Ordinal);
        while (comparisons.Count > 0)
        {
            if (comparisons.Count > 4 || joinFields.Count > 2) return false;
            if (comparisons.Pop().Unwrapped is not S.Expr.Binary comparison) return false;
            if (comparison.Item1.IsAnd)
            {
                comparisons.Push(comparison.Item2.Unwrapped);
                comparisons.Push(comparison.Item3.Unwrapped);
                continue;
            }
            if (!comparison.Item1.IsEqual) return false;
            var matched = false;
            foreach (var l in lhs)
            {
                if (!IsCteKey(comparison.Item2.Unwrapped, left.Item2.Value.Value, l.OutputName)
                    && !IsCteKey(comparison.Item3.Unwrapped, left.Item2.Value.Value, l.OutputName))
                    continue;
                foreach (var r in rhs)
                {
                    if (!Same(l.PhysicalColumn, r.PhysicalColumn)) continue;
                    if ((IsCteKey(comparison.Item2.Unwrapped, left.Item2.Value.Value, l.OutputName)
                         && IsCteKey(comparison.Item3.Unwrapped, right.Item2.Value.Value, r.OutputName))
                        || (IsCteKey(comparison.Item3.Unwrapped, left.Item2.Value.Value, l.OutputName)
                            && IsCteKey(comparison.Item2.Unwrapped, right.Item2.Value.Value, r.OutputName)))
                    {
                        if (!joinFields.Add(l.PhysicalColumn)) return false;
                        matched = true;
                        break;
                    }
                }
                if (matched) break;
            }
            if (!matched) return false;
        }
        if (joinFields.Count != 2) return false;

        var projected = ImmutableArray.CreateBuilder<ProjectionLineage>(merge.Head.Projection.Length);
        var used = new HashSet<string>(StringComparer.Ordinal);
        var usedInputs = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in merge.Head.Projection)
        {
            if (item.Expression.Unwrapped is not S.Expr.Column col) return false;
            var input = lhs.FirstOrDefault(p =>
                TrySelectedKey(col.Item, p.OutputName, left.Item2.Value.Value));
            if (string.IsNullOrEmpty(input.OutputName)
                || !usedInputs.Add(input.OutputName)) return false;
            var alias = item.Alias?.Value.Value ?? input.OutputName;
            if (!SafeName(alias) || !used.Add(alias)) return false;
            projected.Add(new ProjectionLineage(
                alias, input.PhysicalColumn, input.FirstOrdinal));
        }
        var outputColumns = projected.ToImmutable();
        if (!joinFields.All(k => outputColumns.Any(p => Same(p.PhysicalColumn, k))))
            return false;
        diamondJoinKeys = lhs.Where(p => joinFields.Contains(p.PhysicalColumn))
            .OrderBy(p => p.FirstOrdinal).Select(p => p.PhysicalColumn)
            .ToImmutableArray();

        // Live candidate discovery must independently attest EVERY filtered
        // branch against the exact same original physical key tuple chosen
        // by the merge and the outer DML target. An unrelated EXISTS is a
        // nonmultiplying filter in SQL, but not a verified read source in
        // this deliberately closed M07 executable subset.
        foreach (var definition in ctes.Take(2))
        {
            if (definition.Query is not { SetOperations.IsEmpty: true } branchQuery)
                return false;
            if (branchQuery.Head.Where?.Value is null) continue;
            if (branchQuery.Head.From?.Value is not S.TableSource.NamedTable physicalBranch
                || physicalBranch.Item2 is null
                || !SafeName(physicalBranch.Item2.Value.Value)) return false;
            var correlated = branchQuery.Head.Where?.Value.Unwrapped switch
            {
                S.Expr.Exists exists => exists,
                S.Expr.Unary unary when unary.Item1.IsNot
                                     && unary.Item2.Unwrapped is S.Expr.Exists negated => negated,
                _ => null
            };
            if (correlated is null || !ProvenCorrelatedKeyExists(
                correlated, physicalBranch.Item2.Value.Value, physicalTable,
                diamondJoinKeys)) return false;
        }
        outputs = projected.MoveToImmutable();
        return true;
    }

    private static bool TryBuildDirectProjectionChain(
        ImmutableArray<S.Cte> ctes,
        out string finalCte, out ImmutableArray<ProjectionLineage> finalColumns,
        out string physicalTable)
    {
        finalCte = "";
        finalColumns = ImmutableArray<ProjectionLineage>.Empty;
        physicalTable = "";
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < ctes.Length; i++)
        {
            var cte = ctes[i];
            if (!TrySingleName(cte.Name, out var cteName)
                || !seen.Add(cteName)
                || cte.RecursiveScope
                || cte.Query is not { SetOperations.IsEmpty: true } select
                || select.Head.Ctes.Length != 0
                || select.Head.Joins.Length > 1

                || select.Head.Distinct || select.Head.DistinctOn is not null
                || select.Head.GroupBy.Length != 0
                || select.Head.Having is not null || select.OrderBy.Length != 0
                || select.Limit is not null || select.Offset is not null
                || select.FetchPercent is not null || select.FetchWithTies
                || select.Head.Projection.Length is < 1 or > 32
                || select.Head.From?.Value is null
                || (!cte.ColumnAliases.IsEmpty
                    && cte.ColumnAliases.Length != select.Head.Projection.Length))
                return false;

            var named = select.Head.From?.Value as S.TableSource.NamedTable;
            var derived = i == 0 ? select.Head.From?.Value as S.TableSource.DerivedTable : null;
            var derivedColumns = ImmutableArray<ProjectionLineage>.Empty;
            if (i == 0)
            {
                if (named is not null)
                {
                    if (!TryPhysicalTable(named.Item1, out physicalTable))
                        return false;
                }
                else if (derived is null
                         || !TryDescribeDirectDerived(
                             derived, out physicalTable, out derivedColumns))
                    return false;
            }
            else if (named is null
                     || !TrySingleName(named.Item1, out var namedCte)
                     || !Same(namedCte, finalCte))
                return false;

            // Source cardinality is still inspected by the existing
            // physical/self/second JOIN gate. Derived roots permit NO join.
            var knownPhysicalTable = physicalTable;
            if (derived is not null && (select.Head.Joins.Length != 0
                || select.Head.Where?.Value is not null))
                return false;
            if (named is not null
                && select.Head.Joins.Any(join => !ProvenSingletonJoin(join)
                    && !(i == 0 && (HasPhysicalSelfJoinShape(named, join, knownPhysicalTable)
                        || HasDistinctPhysicalJoinShape(named, join, knownPhysicalTable)))))
                return false;

            if (select.Head.Where?.Value is { } filter
                && (named is null
                    || !SafeCteFilter(filter, named, i, knownPhysicalTable)))
                return false;

            var next = ImmutableArray.CreateBuilder<ProjectionLineage>(select.Head.Projection.Length);
            var usedOutputs = new HashSet<string>(StringComparer.Ordinal);
            var usedInputs = new HashSet<string>(StringComparer.Ordinal);
            var qualifier = derived?.Item2.Value ?? named?.Item2?.Value.Value ??
                (i == 0 ? physicalTable.Split('.')[1] : finalCte);
            foreach (var (item, ordinal) in select.Head.Projection.Select((item, ordinal) => (item, ordinal)))
            {
                if (item.Expression.Unwrapped is not S.Expr.Column column)
                    return false;

                string physicalColumn;
                int firstOrdinal;
                string inputName;
                if (i == 0 && derived is null)
                {
                    if (named is null
                        || !TryPhysicalKey(column.Item, named, out inputName))
                        return false;
                    physicalColumn = inputName;
                    firstOrdinal = ordinal;
                }
                else
                {
                    var previousColumns = derived is not null
                        ? derivedColumns : finalColumns;
                    var previous = previousColumns.FirstOrDefault(p =>
                        TrySelectedKey(column.Item, p.OutputName, qualifier));
                    if (string.IsNullOrEmpty(previous.OutputName))
                        return false;
                    inputName = previous.OutputName;
                    physicalColumn = previous.PhysicalColumn;
                    firstOrdinal = previous.FirstOrdinal;
                }
                var output = cte.ColumnAliases.IsEmpty
                    ? item.Alias?.Value.Value ?? inputName
                    : TrySingleName(cte.ColumnAliases[ordinal], out var columnAlias)
                        ? columnAlias : "";
                if (!SafeName(output) || !usedOutputs.Add(output)
                    || !usedInputs.Add(inputName))
                    return false;
                next.Add(new ProjectionLineage(output, physicalColumn, firstOrdinal));
            }
            finalCte = cteName;
            finalColumns = next.MoveToImmutable();
        }
        return !string.IsNullOrEmpty(physicalTable) && !finalColumns.IsDefaultOrEmpty;
    }

    // EXISTS and NOT EXISTS are row filters, never row multipliers. For
    // this first M07 predicate boundary, only a correlated, full-key
    // EXISTS over the already live-attested physical source is admitted.
    // Other query-bearing predicates cannot borrow its unique index.
    private static bool SafeCteFilter(
        S.Expr predicate, S.TableSource.NamedTable root, int hop,
        string physicalSource)
    {
        if (predicate.Unwrapped is S.Expr.Exists exists)
        {
            if (hop != 0 || root.Item2 is null
                || !SafeName(root.Item2.Value.Value))
                return false;
            // The whole WHERE must be the semi-/anti-join predicate.
            // A separate SQL expression around EXISTS needs a distinct
            // proof of deterministic Boolean behavior.
            return ProvenCorrelatedKeyExists(exists, root.Item2.Value.Value, physicalSource);
        }
        if (predicate.Unwrapped is S.Expr.Unary unary && unary.Item1.IsNot
            && unary.Item2.Unwrapped is S.Expr.Exists negated)
            return hop == 0 && root.Item2 is not null
                && ProvenCorrelatedKeyExists(negated, root.Item2.Value.Value, physicalSource);
        return !ContainsQueryPredicate(predicate);
    }

    private static bool ContainsQueryPredicate(S.Expr expr)
    {
        var todo = new Stack<S.Expr>();
        todo.Push(expr);
        var budget = 256;
        while (todo.Count > 0)
        {
            if (--budget < 0) return true;
            switch (todo.Pop().Unwrapped)
            {
                case S.Expr.Exists:
                case S.Expr.InSubquery:
                case S.Expr.ScalarSubquery:
                    return true;
                case S.Expr.Unary unary:
                    todo.Push(unary.Item2);
                    break;
                case S.Expr.Binary binary:
                    todo.Push(binary.Item3.Unwrapped);
                    todo.Push(binary.Item2.Unwrapped);
                    break;
                case S.Expr.FunctionCall function:
                    foreach (var arg in function.Item.Arguments) todo.Push(arg);
                    foreach (var order in function.Item.AggregateOrderBy)
                        todo.Push(order.Expression);
                    break;
                case S.Expr.RegexMatch regex:
                    todo.Push(regex.value);
                    todo.Push(regex.pattern);
                    break;
                case S.Expr.PostgresJsonAccess json:
                    todo.Push(json.value);
                    break;
                case S.Expr.FilteredAggregate filter:
                    todo.Push(filter.Item1);
                    todo.Push(filter.Item2);
                    break;
                case S.Expr.Windowed windowed:
                    todo.Push(windowed.Item1);
                    foreach (var part in windowed.Item2.PartitionBy) todo.Push(part);
                    foreach (var order in windowed.Item2.OrderBy)
                        todo.Push(order.Expression);
                    break;
                case S.Expr.Cast cast:
                    todo.Push(cast.Item1);
                    break;
                case S.Expr.Extract extract:
                    todo.Push(extract.Item2);
                    break;
                case S.Expr.SearchedCase @case:
                    foreach (var branch in @case.Item1.Items)
                    {
                        todo.Push(branch.Condition);
                        todo.Push(branch.Result);
                    }
                    if (@case.Item2?.Value is { } fallback)
                        todo.Push(fallback);
                    break;
                case S.Expr.InList @in:
                    todo.Push(@in.Item1);
                    foreach (var item in @in.Item2.Items) todo.Push(item);
                    break;
                case S.Expr.Between between:
                    todo.Push(between.Item1);
                    todo.Push(between.Item2);
                    todo.Push(between.Item3);
                    break;
                case S.Expr.IsNull isNull:
                    todo.Push(isNull.Item1);
                    break;
                case S.Expr.Column:
                case S.Expr.BoundColumn:
                case S.Expr.Literal:
                case S.Expr.Interval:
                    break;
                // Unknown CLR expression classes must not conceal a
                // correlated/subquery read under an attested key proof.
                default:
                    return true;
            }
        }
        return false;
    }

    private static bool ProvenCorrelatedKeyExists(
        S.Expr.Exists predicate, string outerAlias, string physicalSource,
        IReadOnlyList<string>? requiredKeys = null)
    {
        if (predicate.Item1 is not { SetOperations.IsEmpty: true } query
            || query.Head.Ctes.Length != 0 || query.Head.Joins.Length != 0
            || query.Head.From?.Value is not S.TableSource.NamedTable filtered
            || filtered.Item2 is null || !SafeName(filtered.Item2.Value.Value)
            || Same(outerAlias, filtered.Item2.Value.Value)
            || !TryPhysicalTable(filtered.Item1, out var table)
            || !Same(table, physicalSource)
            || query.Head.Projection.Length != 1
            || query.Head.Projection[0].Expression.Unwrapped is not S.Expr.Literal
            || query.Head.Distinct || query.Head.DistinctOn is not null
            || query.Head.GroupBy.Length != 0 || query.Head.Having is not null
            || query.OrderBy.Length != 0 || query.Limit is not null
            || query.Offset is not null || query.FetchPercent is not null
            || query.FetchWithTies || query.Head.Where?.Value is not { } filter)
            return false;

        var pair = new HashSet<string>(StringComparer.Ordinal);
        var inner = filtered.Item2.Value.Value;
        var pending = new Stack<S.Expr>();
        pending.Push(filter);
        var budget = 256;
        while (pending.Count > 0)
        {
            if (--budget < 0) return false;
            if (pending.Pop().Unwrapped is not S.Expr.Binary binary)
                return false;
            if (binary.Item1.IsAnd)
            {
                pending.Push(binary.Item2.Unwrapped);
                pending.Push(binary.Item3.Unwrapped);
                continue;
            }
            if (!binary.Item1.IsEqual)
                return false;
            if (TryAliasKey(binary.Item2.Unwrapped, inner, out var innerName)
                && TryAliasKey(binary.Item3.Unwrapped, outerAlias, out var outerName)
                || TryAliasKey(binary.Item3.Unwrapped, inner, out innerName)
                && TryAliasKey(binary.Item2.Unwrapped, outerAlias, out outerName))
            {
                if (!Same(innerName, outerName) || !pair.Add(innerName))
                    return false;
            }
            else if (!((TryAliasKey(binary.Item2.Unwrapped, inner, out _)
                      && binary.Item3.Unwrapped is S.Expr.Literal)
                       || (TryAliasKey(binary.Item3.Unwrapped, inner, out _)
                           && binary.Item2.Unwrapped is S.Expr.Literal)))
                return false;
        }
        // Require the whole attested key equality; physical columns are
        // chosen by live index proof, never a caller-provided name list.
        return pair.Count is >= 1 and <= 2
               && pair.All(SafeName)
               && (requiredKeys is null
                   || (requiredKeys.Count == pair.Count
                       && requiredKeys.All(pair.Contains)));
    }

    // The second physical table is not trusted until an independent
    // enabled/unfiltered UNIQUE index is attested with exact integer kinds.
    private static bool HasDistinctPhysicalJoinShape(
        S.TableSource.NamedTable primary, S.Join join, string physicalSource) =>
        primary.Item2 is not null && SafeName(primary.Item2.Value.Value)
        && !join.IsNaturalJoin && join.UsingColumns is null
        && (join.Kind.IsInner || join.Kind.IsLeft)
        && join.Predicate is not null
        && join.Source is S.TableSource.NamedTable secondary
        && secondary.Item2 is not null && SafeName(secondary.Item2.Value.Value)
        && !Same(primary.Item2.Value.Value, secondary.Item2.Value.Value)
        && TryPhysicalTable(secondary.Item1, out var joinedTable)
        && !Same(physicalSource, joinedTable);

    private static bool TryDescribeDistinctPhysicalJoin(
        S.TableSource.NamedTable primary, S.Join join,
        string physicalSource, string targetTable, string[] primaryKeys,
        out string? joinedTable, out ImmutableArray<string> joinedKeys)
    {
        joinedTable = null;
        joinedKeys = ImmutableArray<string>.Empty;
        if (!HasDistinctPhysicalJoinShape(primary, join, physicalSource)
            || join.Source is not S.TableSource.NamedTable secondary
            || !TryPhysicalTable(secondary.Item1, out var physicalJoined)
            || Same(physicalJoined, targetTable)
            || join.Predicate is null || primaryKeys.Length is < 1 or > 2)
            return false;

        var matched = new string?[primaryKeys.Length];
        var pending = new Stack<S.Expr>();
        pending.Push(join.Predicate.Value);
        var budget = 256;
        while (pending.Count > 0)
        {
            if (--budget < 0) return false;
            if (pending.Pop().Unwrapped is not S.Expr.Binary binary) continue;
            if (binary.Item1.IsAnd)
            {
                pending.Push(binary.Item2.Unwrapped);
                pending.Push(binary.Item3.Unwrapped);
                continue;
            }
            if (!binary.Item1.IsEqual) continue;
            for (var i = 0; i < primaryKeys.Length; i++)
            {
                if ((IsCteKey(binary.Item2.Unwrapped, primary.Item2!.Value.Value, primaryKeys[i])
                     && TryAliasKey(binary.Item3.Unwrapped, secondary.Item2!.Value.Value, out var name))
                    || (IsCteKey(binary.Item3.Unwrapped, primary.Item2!.Value.Value, primaryKeys[i])
                        && TryAliasKey(binary.Item2.Unwrapped, secondary.Item2!.Value.Value, out name)))
                {
                    if (matched[i] is not null) return false;
                    matched[i] = name;
                }
            }
        }
        if (matched.Any(x => x is null)
            || matched.Distinct(StringComparer.Ordinal).Count() != primaryKeys.Length)
            return false;
        joinedTable = physicalJoined;
        joinedKeys = matched.Select(x => x!).ToImmutableArray();
        return true;
    }

    private static bool TryAliasKey(S.Expr expression, string alias, out string key)
    {
        key = "";
        if (expression.Unwrapped is not S.Expr.Column column
            || column.Item.Parts.Length != 2
            || !Same(column.Item.Parts[0].Value, alias)
            || !SafeName(column.Item.Parts[1].Value))
            return false;
        key = column.Item.Parts[1].Value;
        return true;
    }

    // A self-JOIN on the same live-attested unique INT key cannot multiply
    // one source row if every key component participates in an ordinary
    // mandatory equality between two distinct table aliases.
    private static bool HasPhysicalSelfJoinShape(
        S.TableSource.NamedTable primary, S.Join join, string physicalTable) =>
        primary.Item2 is not null && SafeName(primary.Item2.Value.Value)
        && !join.IsNaturalJoin && join.UsingColumns is null
        && (join.Kind.IsInner || join.Kind.IsLeft)
        && join.Predicate is not null
        && join.Source is S.TableSource.NamedTable secondary
        && secondary.Item2 is not null && SafeName(secondary.Item2.Value.Value)
        && !Same(primary.Item2.Value.Value, secondary.Item2.Value.Value)
        && TryPhysicalTable(secondary.Item1, out var secondTable)
        && Same(physicalTable, secondTable);

    private static bool ProvenPhysicalSelfJoin(
        S.TableSource.NamedTable primary, S.Join join,
        string physicalTable, string[] uniqueKeys)
    {
        if (!HasPhysicalSelfJoinShape(primary, join, physicalTable)
            || uniqueKeys.Length is < 1 or > 2
            || join.Source is not S.TableSource.NamedTable secondary
            || join.Predicate is null)
            return false;

        var matched = new bool[uniqueKeys.Length];
        var pending = new Stack<S.Expr>();
        pending.Push(join.Predicate.Value);
        var budget = 256;
        while (pending.Count > 0)
        {
            if (--budget < 0) return false;
            if (pending.Pop().Unwrapped is not S.Expr.Binary binary) continue;
            if (binary.Item1.IsAnd)
            {
                pending.Push(binary.Item2.Unwrapped);
                pending.Push(binary.Item3.Unwrapped);
                continue;
            }
            if (!binary.Item1.IsEqual) continue;
            for (var i = 0; i < uniqueKeys.Length; i++)
            {
                var key = uniqueKeys[i];
                if ((IsCteKey(binary.Item2.Unwrapped, primary.Item2!.Value.Value, key)
                     && IsCteKey(binary.Item3.Unwrapped, secondary.Item2!.Value.Value, key))
                    || (IsCteKey(binary.Item3.Unwrapped, primary.Item2!.Value.Value, key)
                        && IsCteKey(binary.Item2.Unwrapped, secondary.Item2!.Value.Value, key)))
                {
                    if (matched[i]) return false;
                    matched[i] = true;
                }
            }
        }
        return matched.All(identity => identity);
    }

    /// <summary>
    /// A closed, uncorrelated derived SELECT with no FROM and one literal
    /// expression always yields exactly one row. CROSS can therefore add
    /// exactly one row per source row; INNER/LEFT with a literal equality
    /// can yield at most one. This is a syntax proof, not an inferred
    /// uniqueness claim about another physical table.
    /// </summary>
    private static bool ProvenSingletonJoin(S.Join join)
    {
        if (join.IsNaturalJoin || join.UsingColumns is not null
            || join.Source is not S.TableSource.DerivedTable derived
            || !SafeName(derived.Item2.Value)
            || derived.Item1 is not { SetOperations.IsEmpty: true } singleton
            || singleton.Head.Ctes.Length != 0 || singleton.Head.From?.Value is not null
            || singleton.Head.Joins.Length != 0
            || singleton.Head.Projection.Length != 1
            || singleton.Head.Projection[0].Expression.Unwrapped is not S.Expr.Literal
            || singleton.Head.Projection[0].Alias is not { } singletonAlias
            || !SafeName(singletonAlias.Value.Value)
            || singleton.Head.Distinct || singleton.Head.DistinctOn is not null
            || singleton.Head.Where?.Value is not null || singleton.Head.GroupBy.Length != 0
            || singleton.Head.Having is not null || singleton.OrderBy.Length != 0
            || singleton.Limit is not null || singleton.Offset is not null
            || singleton.FetchPercent is not null || singleton.FetchWithTies)
            return false;

        if (join.Kind.IsCross)
            return join.Predicate is null;
        if (!join.Kind.IsInner
            && !join.Kind.IsLeft)
            return false;

        return join.Predicate?.Value.Unwrapped is S.Expr.Binary equality
               && equality.Item1.IsEqual
               && equality.Item2.Unwrapped is S.Expr.Literal
               && equality.Item3.Unwrapped is S.Expr.Literal;
    }

    private static bool TrySelectedKey(
        S.Identifier identifier, string expectedKey, string qualifier) =>
        identifier.Parts.Length switch
        {
            1 => Same(identifier.Parts[0].Value, expectedKey),
            2 => Same(identifier.Parts[0].Value, qualifier)
                 && Same(identifier.Parts[1].Value, expectedKey),
            _ => false
        };

    private static bool TrySingleName(S.IdentifierPart identifier, out string name)
    {
        name = identifier.Value;
        return SafeName(name);
    }

    private static bool TryPhysicalTable(S.Identifier identifier, out string table)
    {
        table = "";
        if (identifier.Parts.Length != 2) return false;
        var schema = identifier.Parts[0].Value;
        var name = identifier.Parts[1].Value;
        if (!SafeName(schema) || !SafeName(name)) return false;
        table = schema + "." + name;
        return true;
    }

    private static bool TrySingleName(S.Identifier identifier, out string name)
    {
        name = identifier.Parts.Length == 1 ? identifier.Parts[0].Value : "";
        return SafeName(name);
    }

    private static bool TryPhysicalKey(
        S.Identifier identifier, S.TableSource.NamedTable source, out string key)
    {
        key = "";
        if (identifier.Parts.Length == 1)
        {
            key = identifier.Parts[0].Value;
            return SafeName(key);
        }
        if (identifier.Parts.Length == 2
            && Same(identifier.Parts[0].Value,
                source.Item2?.Value.Value ?? source.Item1.Parts[1].Value))
        {
            key = identifier.Parts[1].Value;
            return SafeName(key);
        }
        return false;
    }

    private static bool TryTargetKey(
        S.Expr expression, string targetTable, out string key)
    {
        key = "";
        if (expression.Unwrapped is not S.Expr.Column column || column.Item.Parts.Length != 3)
            return false;
        var parts = targetTable.Split('.');
        if (!Same(column.Item.Parts[0].Value, parts[0])
            || !Same(column.Item.Parts[1].Value, parts[1]))
            return false;
        key = column.Item.Parts[2].Value;
        return SafeName(key);
    }

    private static bool IsCteKey(S.Expr expression, string qualifier, string key) =>
        expression.Unwrapped is S.Expr.Column column
        && column.Item.Parts.Length == 2
        && Same(column.Item.Parts[0].Value, qualifier)
        && Same(column.Item.Parts[1].Value, key);

    private static bool Same(string left, string right) =>
        string.Equals(left, right, StringComparison.Ordinal);

    private static bool SameOperator(string left, string right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private static bool SafeName(string name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        if (!char.IsAsciiLetter(name[0]) && name[0] != '_') return false;
        return name.Skip(1).All(c => char.IsAsciiLetterOrDigit(c) || c == '_');
    }
}
