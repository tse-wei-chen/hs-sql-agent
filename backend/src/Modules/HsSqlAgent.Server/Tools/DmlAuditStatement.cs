using HsSqlAgent.SqlCore.SqlParsing;

namespace HsSqlAgent.Server.Tools;

// Audit metadata only: never include SQL text, literal values or parameters.
// The two MCP surfaces retain their historical envelope and operation casing.
internal sealed record DmlAuditStatement(
    int Index, string Operation, string TableName, string[] ValueFields, bool HasWhere)
{
    internal static (string Operation, string TableName) DescribeTarget(ParsedStatement parsed) =>
        parsed.Statement switch
        {
            UpdateStatement update => ("UPDATE", IdentifierText(update.Target.Name)),
            DeleteStatement delete => ("DELETE", IdentifierText(delete.Target.Name)),
            InsertStatement insert => ("INSERT", IdentifierText(insert.Target.Name)),
            _ => (parsed.Statement.GetType().Name, "unknown")
        };

    internal static DmlAuditStatement[] DescribeBatch(ParsedDmlBatch batch) =>
        batch.Statements.Select((parsed, index) =>
        {
            var (operation, table) = DescribeTarget(parsed);
            string[] fields = parsed.Statement switch
            {
                UpdateStatement update => update.Assignments.Select(a => IdentifierText(a.Column)).ToArray(),
                InsertStatement insert => insert.Columns.Select(IdentifierText).ToArray(),
                _ => []
            };
            var hasWhere = parsed.Statement switch
            {
                UpdateStatement update => update.Predicate is not null,
                DeleteStatement delete => delete.Predicate is not null,
                _ => false
            };
            return new DmlAuditStatement(index + 1, operation, table, fields, hasWhere);
        }).ToArray();

    private static string IdentifierText(SqlIdentifier identifier) =>
        string.Join('.', identifier.Parts.Select(part => part.Value));
}
