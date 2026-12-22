using System.Collections.Immutable;
using System.Globalization;

namespace SqlAgent.Service.Core.Execution;

/// <summary>
/// Shared Host-only structural gate for one-row SQL Server MERGE matched
/// DELETE and direct-column INT UPDATE. Native physical uniqueness, schema
/// attestation and transaction-held row evidence are still required.
/// </summary>
internal static class SqlServerMergeMatchedDeleteSafety
{
    internal sealed record UpdatedInt(string Column, int Value);

    internal sealed record Shape(
        string Schema, string Table, string KeyColumn, int KeyValue,
        ImmutableArray<UpdatedInt> UpdatedColumns,
        ImmutableArray<UpdatedInt> InsertedColumns)
    {
        internal string PhysicalTable => Schema + "." + Table;
        internal bool IsUpdate => !UpdatedColumns.IsDefaultOrEmpty;
        internal bool IsInsert => !InsertedColumns.IsDefaultOrEmpty;
    }

    internal static bool IsBoundedShape(S.Merge merge)
    {
        try { RequireShape(merge, SqlAgentToolType.MsSqlServer, SqlAgentToolType.MsSqlServer, 1); return true; }
        catch (NotSupportedException) { return false; }
    }

    internal static Shape RequireShape(
        S.Merge merge, SqlAgentToolType source, SqlAgentToolType target, int maxAffectedRows)
    {
        if (source != SqlAgentToolType.MsSqlServer
            || target != SqlAgentToolType.MsSqlServer
            || maxAffectedRows != 1
            || merge.Target.Parts.Length != 2
            || !string.Equals(merge.Target.Parts[0].Value, "dbo", StringComparison.Ordinal)
            || merge.TargetAlias is not { Value: "t" }
            || merge.Source.Alias.Value != "s"
            || merge.Source.SourceColumns.Items.Length is < 1 or > 4
            || merge.Source.SourceValues.Items.Length != merge.Source.SourceColumns.Items.Length
            || ((merge.Matched is null) == (merge.NotMatched is null)))
            throw new NotSupportedException(
                "SQL Server MERGE Host admits one dbo target and one bounded source VALUES row, with exactly one direct matched DELETE, UPDATE or not-matched INSERT action.");

        var key = RequireDirectField(merge.Source.SourceColumns.Items[0]);
        var sourceValues = new int[merge.Source.SourceValues.Items.Length];
        var sourceNames = new string[merge.Source.SourceColumns.Items.Length];
        var names = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < merge.Source.SourceValues.Items.Length; i++)
        {
            var name = RequireDirectField(merge.Source.SourceColumns.Items[i]);
            if (!names.Add(name))
                throw new NotSupportedException(
                    "MERGE source columns must be distinct physical identifiers.");
            var number = ExactInt(merge.Source.SourceValues.Items[i]);
            if (!number.HasValue)
                throw new NotSupportedException(
                    "MERGE source values require exact native INT literals without implicit casts or expressions.");
            sourceValues[i] = number.Value;
            sourceNames[i] = name;
        }

        if (merge.MatchPredicate.Unwrapped is not S.Expr.Binary { Item1.IsEqual: true } match
            || !((IsExactKey(match.Item2, "t", key) && IsExactKey(match.Item3, "s", key))
              || (IsExactKey(match.Item3, "t", key) && IsExactKey(match.Item2, "s", key))))
            throw new NotSupportedException(
                "MERGE requires precisely t.<key> = s.<key> without extra predicates.");

        // A NOT MATCHED INSERT must map every source field exactly once to
        // the same-named physical target, without expressions, defaults,
        // duplicate columns, computed values or an additional MATCHED branch.
        if (merge.Matched is null)
        {
            var insert = merge.NotMatched!.Value;
            if (sourceNames.Length is < 2 or > 4
                || insert.InsertColumns.Items.Length != sourceNames.Length
                || insert.InsertValues.Items.Length != sourceNames.Length)
                throw new NotSupportedException(
                    "SQL Server MERGE INSERT requires one INT primary key plus 1–3 complete direct INT payload fields.");
            var assigned = new HashSet<string>(StringComparer.Ordinal);
            for (var index = 0; index < insert.InsertColumns.Items.Length; index++)
            {
                var field = RequireDirectField(insert.InsertColumns.Items[index]);
                if (!assigned.Add(field)
                    || !sourceNames.Contains(field, StringComparer.Ordinal)
                    || !IsExactKey(insert.InsertValues.Items[index], "s", field))
                    throw new NotSupportedException(
                        "SQL Server MERGE INSERT requires each physical column exactly once from the same-named source field.");
            }
            if (assigned.Count != sourceNames.Length)
                throw new NotSupportedException(
                    "SQL Server MERGE INSERT cannot omit or duplicate source fields.");
            return new Shape("dbo", merge.Target.Parts[1].Value, key,
                sourceValues[0], ImmutableArray<UpdatedInt>.Empty,
                sourceNames.Skip(1).Select((name, index) =>
                    new UpdatedInt(name, sourceValues[index + 1])).ToImmutableArray());
        }

        var updated = ImmutableArray.CreateBuilder<UpdatedInt>();
        switch (merge.Matched.Value)
        {
            case { IsMergeDelete: true }
                when merge.Source.SourceColumns.Items.Length == 1:
                break;
            case S.MergeMatchedAction.MergeUpdate assignments
                when merge.Source.SourceColumns.Items.Length is >= 2 and <= 4
                  && assignments.Item.Items.Length == merge.Source.SourceColumns.Items.Length - 1:
                {
                    var seen = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var assignment in assignments.Item.Items)
                    {
                        var column = RequireDirectField(assignment.Target);
                        if (string.Equals(column, key, StringComparison.Ordinal)
                            || !seen.Add(column))
                            throw new NotSupportedException(
                                "MERGE cannot assign the physical key or repeat an update column.");
                        var index = Array.FindIndex(sourceNames, 1, name =>
                            string.Equals(name, column, StringComparison.Ordinal));
                        if (index < 1 || !IsExactKey(assignment.Value, "s", column))
                            throw new NotSupportedException(
                                "MERGE UPDATE accepts only one direct s.<column> value per physically proven target column.");
                        updated.Add(new UpdatedInt(column, sourceValues[index]));
                    }
                    if (seen.Count != merge.Source.SourceColumns.Items.Length - 1)
                        throw new NotSupportedException(
                            "MERGE UPDATE requires every source payload column to be assigned exactly once.");
                    break;
                }
            default:
                throw new NotSupportedException(
                    "MERGE matched approval permits DELETE or bounded direct-column UPDATE only, never INSERT or mixed actions.");
        }
        return new Shape("dbo", merge.Target.Parts[1].Value, key,
            sourceValues[0], updated.ToImmutable(), ImmutableArray<UpdatedInt>.Empty);
    }

    internal static void RequireExactSourceLiterals(
        S.Merge merge, Shape shape, string? rawSql)
    {
        if (string.IsNullOrWhiteSpace(rawSql))
            throw new NotSupportedException("MERGE requires the original verified SQL source text.");

        var allowed = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            [shape.KeyColumn] = shape.KeyValue
        };
        foreach (var cell in shape.UpdatedColumns) allowed.Add(cell.Column, cell.Value);
        foreach (var cell in shape.InsertedColumns) allowed.Add(cell.Column, cell.Value);
        for (var i = 0; i < merge.Source.SourceValues.Items.Length; i++)
        {
            var column = RequireDirectField(merge.Source.SourceColumns.Items[i]);
            var source = merge.Source.SourceValues.Items[i].SourceSpan;
            if (!allowed.TryGetValue(column, out var expected)
                || source.Start < 0 || source.End <= source.Start || source.End > rawSql.Length)
                throw new NotSupportedException(
                    "MERGE literal source span or column identity is not proven.");
            var token = rawSql.AsSpan(source.Start, source.End - source.Start).Trim();
            if (!int.TryParse(token, NumberStyles.AllowLeadingSign,
                    CultureInfo.InvariantCulture, out var actual)
                || actual != expected)
                throw new NotSupportedException(
                    "MERGE values must use plain exact INT source tokens; no fractional, scientific or implicit coercion.");
        }
    }

    private static string RequireDirectField(S.IdentifierPart part)
    {
        if (string.IsNullOrWhiteSpace(part.Value) || part.Value.StartsWith("__", StringComparison.Ordinal))
            throw new NotSupportedException("Invalid MERGE source column.");
        return part.Value;
    }

    private static string RequireDirectField(S.Identifier identifier)
    {
        if (identifier.Parts.Length != 1
            || string.IsNullOrWhiteSpace(identifier.Parts[0].Value)
            || identifier.Parts[0].Value.StartsWith("__", StringComparison.Ordinal))
            throw new NotSupportedException(
                "MERGE requires a single direct physical identifier without a reserved preview prefix.");
        return identifier.Parts[0].Value;
    }

    private static int? ExactInt(S.Expr expression) => expression.Unwrapped switch
    {
        S.Expr.Literal { Item: S.ScalarValue.Integer { Item: var number } } when number is >= int.MinValue and <= int.MaxValue => (int)number,
        S.Expr.Literal { Item: S.ScalarValue.Decimal { Item: var number } } when number == decimal.Truncate(number)
            && number is >= int.MinValue and <= int.MaxValue => (int)number,
        _ => null
    };

    private static bool IsExactKey(S.Expr expression, string alias, string key) =>
        expression.Unwrapped is S.Expr.Column { Item.Parts.Length: 2 } column
        && string.Equals(column.Item.Parts[0].Value, alias, StringComparison.Ordinal)
        && string.Equals(column.Item.Parts[1].Value, key, StringComparison.Ordinal);
}
