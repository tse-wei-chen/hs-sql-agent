using System.Collections.Immutable;
using HsSqlCore.Compiler;

namespace SqlAgent.Service.Core.Execution;

/// <summary>
/// One bounded M09 source shape for SQLite, PostgreSQL, MySQL and SQL Server.
/// Host attests each distinct physical table; when PostgreSQL source and
/// insert target coincide, a single real catalog proof is sufficient only
/// with the same transaction-held source write-exclusion lock.
/// Neither caller-provided virtual metadata nor arbitrary INSERT SELECT joins
/// can promote themselves to this proof.
/// </summary>
internal static class NativeInsertSelectSafety
{
    internal static (S.Query Query, ImmutableArray<string> OutputColumns, string PhysicalSource) RequireShape(
        S.Insert insert,
        SqlAgentToolType sourceDialect,
        SqlAgentToolType targetProvider,
        int maxAffectedRows)
    {
        if (sourceDialect != targetProvider ||
            sourceDialect is not (SqlAgentToolType.Sqlite or SqlAgentToolType.Postgres or SqlAgentToolType.MySQL or SqlAgentToolType.MsSqlServer))
            throw new NotSupportedException(
                "INSERT SELECT source-row approval requires the same native SQLite, PostgreSQL, MySQL or SQL Server source and target dialect.");
        if (maxAffectedRows <= 0 || maxAffectedRows == int.MaxValue)
            throw new NotSupportedException(
                "Bounded native INSERT SELECT requires a positive finite maximum affected-row policy.");
        if (insert.Conflict is not null)
            throw new NotSupportedException(
                "Bounded native INSERT SELECT source-row approval rejects conflict and target aliases.");

        // MySQL 8.4 has no native RETURNING; SQL Server 2022 has proven
        // OUTPUT INSERTED direct columns, whose no-trigger assurance and
        // physical catalog proof are independently enforced by the compiler
        // and the existing Host DML plan path. Keep the closed direct-column
        // whitelist below for both OUTPUT and RETURNING.
        if (targetProvider == SqlAgentToolType.MySQL && !insert.Returning.IsEmpty)
            throw new NotSupportedException("MySQL 8.4 INSERT SELECT has no native RETURNING support.");

        // RETURNING produces rows only after the already approved mutation.
        // F# owns native dialect/version/type validation; Host deliberately
        // admits only a bounded list of distinct direct target columns.
        // Generated target values are not pretended to be previewed source rows.
        if (!insert.Returning.IsEmpty)
        {
            var seenReturning = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in insert.Returning)
            {
                if (item is not S.ReturningItem.ReturningColumn { Item2: null } column
                    || column.Item1.Parts.Length != 1
                    || column.Item1.Parts[0].Value is "*" or ""
                    || !seenReturning.Add(column.Item1.Parts[0].Value))
                    throw new NotSupportedException(
                        "Bounded native INSERT SELECT RETURNING requires distinct unqualified direct target columns; wildcard, aliases and expressions remain fail-closed.");
            }
            if (seenReturning.Count > 32)
                throw new NotSupportedException(
                    "Bounded native INSERT SELECT RETURNING is limited to 32 direct target columns.");
        }
        if (insert.Target.Parts.Length != 2
            || !IsAllowedSchema(insert.Target.Parts[0].Value, targetProvider)
            || string.IsNullOrWhiteSpace(insert.Target.Parts[1].Value)
            || (targetProvider == SqlAgentToolType.Postgres
                && insert.Target.Parts[1].Value.StartsWith("pg_", StringComparison.OrdinalIgnoreCase)))
            throw new NotSupportedException(
                "Bounded native INSERT SELECT requires a schema-qualified main table target.");
        if (insert.Input is not S.InsertInput.QuerySource sourceInput)
            throw new NotSupportedException(
                "Bounded native INSERT SELECT requires a direct bounded SELECT source.");

        // The compatibility adapter represents ordinary single-SELECT
        // statements as SelectStatement, not QueryStatement.
        var query = sourceInput.Item;
        var head = query.Head;
        if (!query.SetOperations.IsEmpty || !query.OrderBy.IsEmpty || query.Limit is not null
            || query.Offset is not null || query.FetchPercent is not null || query.FetchWithTies
            || !head.Ctes.IsEmpty || head.Distinct || !head.Joins.IsEmpty
            || !head.GroupBy.IsEmpty || head.Having is not null)
            throw new NotSupportedException(
                "Bounded native INSERT SELECT source approval rejects CTEs, JOINs, set operations, grouping, paging and ordering.");

        if (head.From?.Value is not S.TableSource.NamedTable source || source.Item2 is not null
            || source.Item1.Parts.Length != 2
            || !IsAllowedSchema(source.Item1.Parts[0].Value, targetProvider)
            || !string.Equals(source.Item1.Parts[0].Value, insert.Target.Parts[0].Value,
                targetProvider is SqlAgentToolType.Postgres or SqlAgentToolType.MySQL
                    ? StringComparison.Ordinal
                    : StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(source.Item1.Parts[1].Value)
            || source.Item1.Parts[1].Value.StartsWith("sqlite_", StringComparison.OrdinalIgnoreCase)
            || (targetProvider == SqlAgentToolType.Postgres
                && source.Item1.Parts[1].Value.StartsWith("pg_", StringComparison.OrdinalIgnoreCase)))
            throw new NotSupportedException(
                "Bounded native INSERT SELECT requires one explicit physical main source table.");

        if (!HasBoundedSourcePredicate(head.Where?.Value))
            throw new NotSupportedException(
                "Bounded native INSERT SELECT requires one to four units of direct-column =/IN/BETWEEN/IS NULL/IS NOT NULL conditions joined by bounded AND/OR.");

        if (insert.Columns.IsEmpty || insert.Columns.Length != head.Projection.Length)
            throw new NotSupportedException(
                "Bounded native INSERT SELECT requires one explicit target column per direct source projection.");

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var columns = ImmutableArray.CreateBuilder<string>(insert.Columns.Length);
        for (var index = 0; index < insert.Columns.Length; index++)
        {
            var target = insert.Columns[index];
            var projection = head.Projection[index];
            if (!seen.Add(target.Value)
                || projection.Expression.Unwrapped is not S.Expr.Column { Item.Parts.Length: 1 }
                || projection.Alias is not null)
                throw new NotSupportedException(
                    "Bounded native INSERT SELECT supports only unique target columns and direct unaliased column projections.");
            columns.Add(target.Value);
        }
        return (query, columns.ToImmutable(),
            source.Item1.Parts[0].Value + "." + source.Item1.Parts[1].Value);
    }

    // Only the already-attested single table may supply the source rows.
    // Admission is structural: no SQL text matching, functions, expressions,
    // NOT, subqueries or implicit arbitrary tautologies. Each equality
    // literal, IN member, and BETWEEN endpoint consumes one unit; a direct
    // column IS [NOT] NULL consumes one unit too, without allowing an
    // unlimited number of NULL checks. Iterative budgets reject broad trees.
    private static bool HasBoundedSourcePredicate(S.Expr? predicate)
    {
        if (predicate is null) return false;
        const int maxTerms = 4;
        const int maxNodes = 2 * maxTerms - 1;
        var pending = new Stack<S.Expr>();
        pending.Push(predicate);
        var nodes = 0;
        var terms = 0;
        while (pending.Count > 0)
        {
            if (++nodes > maxNodes) return false;
            var current = pending.Pop().Unwrapped;
            if (current is S.Expr.Binary combination
                && (combination.Item1.IsAnd || combination.Item1.IsOr))
            {
                pending.Push(combination.Item3);
                pending.Push(combination.Item2);
            }
            else if (current is S.Expr.Binary equality
                && equality.Item1.IsEqual
                && equality.Item2.Unwrapped is S.Expr.Column { Item.Parts.Length: 1 }
                && equality.Item3.Unwrapped is S.Expr.Literal { Item.IsNull: false })
            {
                if (++terms > maxTerms) return false;
            }
            else if (current is S.Expr.InList { Item3: false } membership
                && membership.Item1.Unwrapped is S.Expr.Column { Item.Parts.Length: 1 }
                && !membership.Item2.Items.IsEmpty)
            {
                if (membership.Item2.Items.Length > maxTerms - terms
                    || membership.Item2.Items.Any(item => item.Unwrapped is not S.Expr.Literal { Item.IsNull: false }))
                    return false;
                terms += membership.Item2.Items.Length;
            }
            else if (current is S.Expr.Between { Item4: false } range
                && range.Item1.Unwrapped is S.Expr.Column { Item.Parts.Length: 1 }
                && range.Item2.Unwrapped is S.Expr.Literal { Item.IsNull: false }
                && range.Item3.Unwrapped is S.Expr.Literal { Item.IsNull: false })
            {
                // Both inclusive bounds are comparison operands. Count both
                // against the shared four-literal budget; do not expand into
                // unchecked SQL text or admit NOT/computed/NULL endpoints.
                if (maxTerms - terms < 2) return false;
                terms += 2;
            }
            else if (current is S.Expr.IsNull nullCheck
                && nullCheck.Item1.Unwrapped is S.Expr.Column { Item.Parts.Length: 1 })
            {
                // IS NULL and IS NOT NULL both have native two-valued
                // NULL-test semantics and require an actual source column.
                // Both spend one of the shared four comparison-budget units.
                if (++terms > maxTerms) return false;
            }
            else return false;
        }
        return terms > 0;
    }

    internal static bool IsBoundedShape(S.Insert insert, SqlAgentToolType provider)
    {
        try
        {
            RequireShape(insert, provider, provider, 1);
            return true;
        }
        catch (NotSupportedException)
        {
            return false;
        }
    }

    private static bool IsAllowedSchema(string schema, SqlAgentToolType provider) =>
        provider == SqlAgentToolType.Sqlite
            ? string.Equals(schema, "main", StringComparison.OrdinalIgnoreCase)
            : provider == SqlAgentToolType.MsSqlServer
                ? string.Equals(schema, "dbo", StringComparison.OrdinalIgnoreCase)
                : !string.IsNullOrWhiteSpace(schema)
              && (provider != SqlAgentToolType.MySQL
                  || !new[] { "mysql", "sys", "performance_schema", "information_schema" }
                      .Contains(schema, StringComparer.OrdinalIgnoreCase))
              && !schema.StartsWith("pg_", StringComparison.OrdinalIgnoreCase)
              && !string.Equals(schema, "information_schema", StringComparison.OrdinalIgnoreCase)
              && !schema.Contains('.');
}
