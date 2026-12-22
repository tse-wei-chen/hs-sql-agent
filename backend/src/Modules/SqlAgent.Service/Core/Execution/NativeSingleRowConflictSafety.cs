using System.Collections.Immutable;
using System.Globalization;
using HsSqlCore.Compiler.Enums;

namespace SqlAgent.Service.Core.Execution;

/// <summary>
/// Bounded structural admission, shared between native SQLite and PostgreSQL.
/// A real provider-minted, transaction-revalidated physical UNIQUE key proof is
/// still required. Never authorizes direct SQL execution or cross-provider reuse.
/// </summary>
internal static class NativeSingleRowConflictSafety
{
    internal enum ProposedKind { Text, ExactInteger, SqlNull }

    internal sealed record ProposedValue(string Column, ProposedKind Kind, long Integer = 0);

    internal sealed record Shape(
        string UniqueKeyColumn,
        long UniqueKeyValue,
        ImmutableArray<string> UpdatedColumns = default,
        ImmutableArray<ProposedValue> ProposedValues = default);

    internal static long? ExactIntegerLiteral(S.Expr expression)
    {
        static decimal? Number(S.Expr value) => value.Unwrapped switch
        {
            S.Expr.Literal { Item: S.ScalarValue.Integer n } => n.Item,
            S.Expr.Literal { Item: S.ScalarValue.Decimal n } => n.Item,
            _ => null
        };

        decimal? candidate = expression.Unwrapped switch
        {
            S.Expr.Unary { Item1.IsNegate: true } unary => -Number(unary.Item2),
            S.Expr.Unary { Item1.IsPositive: true } unary => Number(unary.Item2),
            _ => Number(expression)
        };
        return candidate is decimal n
            && n == decimal.Truncate(n)
            && n >= long.MinValue && n <= long.MaxValue
            ? (long)n : null;
    }

    internal static bool IsBoundedShape(S.Insert insert) =>
        IsBoundedShape(insert, SqlAgentToolType.Sqlite)
        || IsBoundedShape(insert, SqlAgentToolType.Postgres)
        || IsBoundedUpdateShape(insert);

    internal static bool IsBoundedUpdateShape(S.Insert insert)
    {
        try { RequireShape(insert, SqlAgentToolType.Postgres, SqlAgentToolType.Postgres, 1, update: true); return true; }
        catch (NotSupportedException) { return false; }
    }

    private static bool IsBoundedShape(S.Insert insert, SqlAgentToolType dialect)
    {
        try { RequireShape(insert, dialect, dialect, 1); return true; }
        catch (NotSupportedException) { return false; }
    }

    internal static Shape RequireShape(
        S.Insert insert,
        SqlAgentToolType source,
        SqlAgentToolType target,
        int maxAffectedRows,
        bool update = false)
    {
        if (source != target || target is not (SqlAgentToolType.Sqlite or SqlAgentToolType.Postgres))
            throw new NotSupportedException(
                "Native conflict skip requires identical SQLite or PostgreSQL source and target.");
        if (maxAffectedRows != 1)
            throw new NotSupportedException(
                "Native conflict skip requires a strict one-row affected-row cap.");
        var conflict = insert.Conflict?.Value;
        var assignments = (conflict?.Action as S.InsertConflictAction.UpdateProposedValues)?.Item.Items;
        var rows = insert.Rows;
        if (conflict is null
            || (update
                ? target != SqlAgentToolType.Postgres
                    || assignments is null || assignments.Length is < 1 or > 4
                    || insert.Columns.Length != assignments.Length + 1
                : !conflict.Action.IsDoNothing)
            || conflict.TargetColumns?.Value.Items.Length != 1
            || rows.Length != 1
            || (target == SqlAgentToolType.Sqlite && !insert.Returning.IsEmpty))
            throw new NotSupportedException(
                "Native conflict approval requires one explicit UNIQUE key and one VALUES row; SQLite DO NOTHING forbids RETURNING, while PostgreSQL permits only independently proven direct-column result projections.");

        var targetIdentifier = conflict.TargetColumns.Value.Items[0];
        if (targetIdentifier.Parts.Length != 1)
            throw new NotSupportedException(
                "Native conflict target must be an unqualified UNIQUE key column.");
        var key = targetIdentifier.Parts[0].Value;
        var comparison = target == SqlAgentToolType.Postgres
            ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var matches = insert.Columns.Select((col, index) => (col, index))
            .Where(item => string.Equals(item.col.Value, key, comparison))
            .ToArray();
        if (matches.Length != 1
            || rows[0].Length != insert.Columns.Length)
            throw new NotSupportedException(
                "Native conflict key must occur exactly once in a complete explicit INSERT column list.");

        long? exactInteger = rows[0][matches[0].index].Unwrapped switch
        {
            S.Expr.Literal { Item: S.ScalarValue.Integer n } => n.Item,
            S.Expr.Literal { Item: S.ScalarValue.Decimal { Item: var number } }
                when number == decimal.Truncate(number)
                  && number >= long.MinValue && number <= long.MaxValue =>
                (long)number,
            _ => null
        };
        if (exactInteger is null)
            throw new NotSupportedException(
                "Native conflict skip requires a non-null exact INT64 UNIQUE key literal.");
        if (!update)
        {
            // Conflict-skip attests one physical key, not other INSERT fields,
            // so the only safe returned projection is that exact key. A skip
            // returns zero actual rows; no preview data is disclosed instead.
            if (!insert.Returning.IsEmpty
                && (target != SqlAgentToolType.Postgres
                    || insert.Returning.Length != 1
                    || insert.Returning[0] is not S.ReturningItem.ReturningColumn
                    { Item1.Parts.Length: 1, Item2: null } returnedKey
                    || !string.Equals(returnedKey.Item1.Parts[0].Value,
                        key, StringComparison.Ordinal)))
                throw new NotSupportedException(
                    "Native PostgreSQL DO NOTHING RETURNING permits only its single, exact, unqualified physical UNIQUE key.");
            return new Shape(key, exactInteger.Value);
        }

        // The entire proposed row must be visible and every value column must
        // receive its identically named EXCLUDED value. No partial updates,
        // duplicate SET targets or implicit source values can be approved.
        var seen = new HashSet<string>(StringComparer.Ordinal) { key };
        // Fingerprint field lookup folds case, unlike PostgreSQL quoted names.
        var fingerprintNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { key };
        var updated = ImmutableArray.CreateBuilder<string>(assignments!.Length);
        var proposedValues = ImmutableArray.CreateBuilder<ProposedValue>(assignments!.Length);
        foreach (var assignment in assignments!)
        {
            if (assignment.Target.Parts.Length != 1
                || assignment.Value is not S.ConflictValue.ConflictProposedColumn { Item: { Parts.Length: 1 } proposed })
                throw new NotSupportedException(
                    "Native PostgreSQL conflict update requires only SET column = EXCLUDED.column assignments.");
            var name = assignment.Target.Parts[0].Value;
            if (!string.Equals(name, proposed.Parts[0].Value, StringComparison.Ordinal)
                || !seen.Add(name)
                || !fingerprintNames.Add(name))
                throw new NotSupportedException(
                    "PostgreSQL conflict UPDATE rejects case-folded row-fingerprint column ambiguity.");
            var ordinal = -1;
            for (var index = 0; index < insert.Columns.Length; index++)
                if (string.Equals(insert.Columns[index].Value, name, StringComparison.Ordinal))
                {
                    if (ordinal >= 0)
                        throw new NotSupportedException("Duplicate PostgreSQL INSERT column cannot be approved.");
                    ordinal = index;
                }
            if (ordinal < 0)
                throw new NotSupportedException(
                    "Native PostgreSQL conflict update requires an explicit literal value for each updated column.");
            var expression = rows[0][ordinal];
            var kind = expression.Unwrapped switch
            {
                S.Expr.Literal { Item: S.ScalarValue.Text } => ProposedKind.Text,
                S.Expr.Literal { Item.IsNull: true } => ProposedKind.SqlNull,
                _ when ExactIntegerLiteral(expression) is not null => ProposedKind.ExactInteger,
                _ => throw new NotSupportedException(
                    "Native PostgreSQL conflict update requires exact TEXT, signed INT64 or SQL NULL literals; no casts or expressions.")
            };
            updated.Add(name);
            proposedValues.Add(new ProposedValue(name, kind,
                kind == ProposedKind.ExactInteger ? ExactIntegerLiteral(expression)!.Value : 0));
        }
        if (seen.Count != insert.Columns.Length
            || insert.Columns.Any(col => !seen.Contains(col.Value)))
            throw new NotSupportedException(
                "Native PostgreSQL conflict update must update all and only explicitly inserted non-key columns.");

        // RETURNING is only the post-commit projection of columns already
        // covered by the sealed physical before/after plan. Never permit an
        // expression, wildcard, system field, alias or ambiguous identifier
        // to expand the native approval's row or effect scope.
        if (!insert.Returning.IsEmpty)
        {
            if (insert.Returning.Length > insert.Columns.Length
                || insert.Returning.Length > 5)
                throw new NotSupportedException(
                    "Native PostgreSQL conflict UPDATE RETURNING is bounded to at most five approved physical fields.");
            var returningNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in insert.Returning)
            {
                if (item is not S.ReturningItem.ReturningColumn { Item1.Parts.Length: 1, Item2: null } direct
                    || !seen.Contains(direct.Item1.Parts[0].Value)
                    || !returningNames.Add(direct.Item1.Parts[0].Value))
                    throw new NotSupportedException(
                        "Native PostgreSQL conflict UPDATE RETURNING requires distinct unqualified direct approved columns.");
            }
        }

        // User-chosen physical identifiers must not override synthetic
        // approval display labels (notably __action) or other before/after
        // fields. An ambiguous preview must never mint an execution approval.
        var displayFields = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "__action" };
        if (!displayFields.Add(key))
            throw new NotSupportedException(
                "PostgreSQL conflict key collides with an approval preview field.");
        foreach (var name in updated)
            if (!displayFields.Add("__before_" + name)
                || !displayFields.Add("__after_" + name))
                throw new NotSupportedException(
                    "PostgreSQL physical identifiers collide with approval before/after preview fields.");
        return new Shape(key, exactInteger.Value,
            updated.MoveToImmutable(), proposedValues.MoveToImmutable());
    }

    /// <summary>
    /// F# can normalize exponent/decimal tokens such as 1e10 and 42.0 into
    /// integral numeric values. The Host requires their original source token
    /// to be a plain decimal integer, verified against the closed AST value.
    /// </summary>
    internal static void RequireExactIntegerSourceTokens(
        S.Insert insert, Shape shape, string? rawSql)
    {
        if (shape.ProposedValues.IsDefaultOrEmpty
            || !shape.ProposedValues.Any(value => value.Kind == ProposedKind.ExactInteger))
            return;
        if (string.IsNullOrEmpty(rawSql)
            || insert.Rows is not { Length: 1 } rows)
            throw new NotSupportedException(
                "PostgreSQL typed UPDATE requires original SQL for integer-source proof.");

        foreach (var proof in shape.ProposedValues)
        {
            if (proof.Kind != ProposedKind.ExactInteger)
                continue;
            var ordinal = -1;
            for (var i = 0; i < insert.Columns.Length; i++)
                if (string.Equals(insert.Columns[i].Value,
                        proof.Column, StringComparison.Ordinal))
                {
                    if (ordinal >= 0)
                        throw new NotSupportedException("Duplicate integer-source column.");
                    ordinal = i;
                }
            if (ordinal < 0)
                throw new NotSupportedException("Missing integer-source column.");
            var expression = rows[0][ordinal];
            var span = expression.SourceSpan;
            if (span.Start < 0 || span.End <= span.Start || span.End > rawSql.Length)
                throw new NotSupportedException(
                    "PostgreSQL typed UPDATE needs valid F# integer source spans.");
            var source = rawSql.AsSpan(span.Start, span.End - span.Start).Trim();
            if (!long.TryParse(source, NumberStyles.AllowLeadingSign,
                    CultureInfo.InvariantCulture, out var sourceValue)
                || sourceValue != proof.Integer
                || ExactIntegerLiteral(expression) != sourceValue)
                throw new NotSupportedException(
                    "PostgreSQL typed UPDATE requires a plain decimal integer token " +
                    "equal to its F# AST value; exponents and fractional spellings are denied.");
        }
    }
}
