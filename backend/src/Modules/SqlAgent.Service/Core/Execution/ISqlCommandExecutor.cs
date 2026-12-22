using System.Data.Common;

namespace SqlAgent.Service.Core.Execution;

public sealed class QueryExecutionResult(
    IReadOnlyList<IReadOnlyDictionary<string, object?>> rows,
    int rowCount,
    TimeSpan duration,
    IReadOnlyList<string> diagnostics)
{
    public IReadOnlyList<IReadOnlyDictionary<string, object?>> Rows { get; } = rows;
    public int RowCount { get; } = rowCount;
    public TimeSpan Duration { get; } = duration;
    public IReadOnlyList<string> Diagnostics { get; } = diagnostics;
}

public interface ISqlCommandExecutor
{
    Task<QueryExecutionResult> ExecuteQueryAsync(
        CompiledSqlCommand command, DbConnection openConnection,
        int commandTimeoutSeconds, CancellationToken cancellationToken);
}