using HsSqlCore.Compiler.SqlParsing;

namespace HsSqlAgent.Server.Tools;

// Audit metadata only: never include SQL text, literal values or parameters.
// The two MCP surfaces retain their historical envelope and operation casing.
internal sealed record DmlAuditStatement(
    int Index, string Operation, string TableName, string[] ValueFields, bool HasWhere)
{
    internal static (string Operation, string TableName) DescribeTarget(SqlDocument parsed) =>
        parsed.Syntax switch
        {
            S.Statement.UpdateStatement { Item: var update } => ("UPDATE", IdentifierText(update.Target)),
            S.Statement.DeleteStatement { Item: var delete } => ("DELETE", IdentifierText(delete.Target)),
            S.Statement.InsertStatement { Item: var insert } => ("INSERT", IdentifierText(insert.Target)),
            S.Statement.MergeStatement merge => ("MERGE", IdentifierText(merge.Item.Target)),
            _ => (parsed.Syntax.GetType().Name, "unknown")
        };

    internal static DmlAuditStatement[] DescribeBatch(SqlMutationBatch batch) =>
        batch.Statements.Select((parsed, index) =>
        {
            var (operation, table) = DescribeTarget(parsed);
            string[] fields = parsed.Syntax switch
            {
                S.Statement.UpdateStatement { Item: var update } => update.Assignments.Select(a => IdentifierText(a.Target)).ToArray(),
                S.Statement.InsertStatement { Item: var insert } => insert.Columns.Select(c => c.Value).ToArray(),
                _ => []
            };
            var hasWhere = parsed.Syntax switch
            {
                S.Statement.UpdateStatement { Item: var update } => update.Where is not null,
                S.Statement.DeleteStatement { Item: var delete } => delete.Where is not null,
                _ => false
            };
            return new DmlAuditStatement(index + 1, operation, table, fields, hasWhere);
        }).ToArray();

    private static string IdentifierText(S.Identifier identifier) =>
        string.Join('.', identifier.Parts.Select(part => part.Value));
}
