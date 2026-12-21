using System.Collections.Immutable;
using System.Diagnostics;
using HsSqlCore.Compiler;
using HsSqlCore.Compiler.Core.Compilation;
using HsSqlCore.Compiler.Core.Pipeline;
using HsSqlCore.Compiler.Enums;
using HsSqlCore.Compiler.SqlParsing;
using Xunit;

namespace SqlAgent.Test.Services;

public sealed class CoreRendererDocumentBudgetTests
{
    [Fact]
    public void ParsedAst_OversizedQuotedIdentifier_IsDeniedBeforeEscapingAllocation()
    {
        var parsed = SqlDocument.ParseDml("DELETE FROM users WHERE id = 1", SqlAgentToolType.Postgres)
            .WithMutationTarget(new string('x', 16_777_217));

        var ownerThread = Environment.CurrentManagedThreadId;
        long renderingAllocation = -1;
        var subscriptions = new List<IDisposable>();
        using var observer = DiagnosticListener.AllListeners.Subscribe(new Observer<DiagnosticListener>(source =>
        {
            if (source.Name != "HsSqlAgent.SqlCore.Compiler") return;
            lock (subscriptions) subscriptions.Add(source.Subscribe(new Observer<KeyValuePair<string, object?>>(measurement =>
            {
                if (Environment.CurrentManagedThreadId != ownerThread || measurement.Key != "StageCompleted"
                    || measurement.Value is not { } data) return;
                object? Get(string name) => data.GetType().GetProperty(name)!.GetValue(data);
                if (Equals(Get("Stage"), "Rendering"))
                    renderingAllocation = Convert.ToInt64(Get("AllocatedBytes"));
            })));
        }));
        try
        {
            var error = Assert.Throws<SqlCompilationException>(() => SqlCoreFacade.CompileDml(
                parsed, SqlAgentToolType.Postgres, new SqlPlanValidationContext("document-output-budget-v1")));
            Assert.Equal("SQL_COMPILER_RENDERED_OUTPUT_LIMIT", error.Diagnostic?.Code);
            Assert.Equal(SqlDiagnosticStage.RenderingInvariant, error.Diagnostic?.Stage);
            Assert.Equal(SqlDiagnosticCategory.Resource, error.Diagnostic?.Category);
            Assert.InRange(renderingAllocation, 0, 8_000_000);
        }
        finally
        {
            lock (subscriptions) foreach (var subscription in subscriptions) subscription.Dispose();
        }
    }

    private sealed class Observer<T>(Action<T> next) : IObserver<T>
    {
        public void OnNext(T value) => next(value);
        public void OnCompleted() { }
        public void OnError(Exception error) { }
    }
}
