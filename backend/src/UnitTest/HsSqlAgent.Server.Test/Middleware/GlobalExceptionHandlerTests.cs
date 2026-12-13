using System.Text.Json;
using HsSqlAgent.Server.Middleware;
using HsSqlAgent.Server.Filters;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using SqlAgent.Service.Core.Execution;
using Xunit;

namespace HsSqlAgent.Server.Test.Middleware;

public sealed class GlobalExceptionHandlerTests
{
    [Fact]
    public async Task CommitOutcomeUnknown_ReturnsStableNonRetryableHttpContract()
    {
        var environment = new Mock<IWebHostEnvironment>();
        environment.SetupGet(x => x.EnvironmentName).Returns("Production");
        using var services = new ServiceCollection()
            .AddSingleton(environment.Object)
            .BuildServiceProvider();
        var context = new DefaultHttpContext
        {
            RequestServices = services
        };
        using var responseStream = new MemoryStream();
        context.Response.Body = responseStream;

        var providerError = new IOException("Socket closed after the provider sent COMMIT.");
        var unknown = new DmlCommitOutcomeUnknownException(providerError);
        var handler = new GlobalExceptionHandler(
            Mock.Of<ILogger<GlobalExceptionHandler>>());

        Assert.True(await handler.TryHandleAsync(
            context, unknown, TestContext.Current.CancellationToken));
        Assert.Equal(StatusCodes.Status500InternalServerError, context.Response.StatusCode);

        responseStream.Position = 0;
        using var document = await JsonDocument.ParseAsync(
            responseStream, cancellationToken: TestContext.Current.CancellationToken);
        var result = document.RootElement;
        Assert.Equal("dml.commit_outcome_unknown", result.GetProperty("code").GetString());
        Assert.Equal("outcome_unknown", result.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, result.GetProperty("committed").ValueKind);
        Assert.False(result.GetProperty("retryable").GetBoolean());
        Assert.Contains("may already have committed", result.GetProperty("error").GetString(),
            StringComparison.OrdinalIgnoreCase);
        Assert.False(result.TryGetProperty("detail", out var detail) &&
                     detail.ValueKind == JsonValueKind.String);
    }

    [Fact]
    public async Task RollbackOutcomeUnknown_ReturnsStableNonRetryableHttpContract()
    {
        var environment = new Mock<IWebHostEnvironment>();
        environment.SetupGet(x => x.EnvironmentName).Returns("Production");
        using var services = new ServiceCollection()
            .AddSingleton(environment.Object)
            .BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        using var responseStream = new MemoryStream();
        context.Response.Body = responseStream;

        var unknown = new DmlRollbackOutcomeUnknownException(
            new IOException("Target DML failed."),
            new IOException("Rollback acknowledgement was lost."));
        var handler = new GlobalExceptionHandler(
            Mock.Of<ILogger<GlobalExceptionHandler>>());

        Assert.True(await handler.TryHandleAsync(
            context, unknown, TestContext.Current.CancellationToken));
        Assert.Equal(StatusCodes.Status500InternalServerError, context.Response.StatusCode);

        responseStream.Position = 0;
        using var document = await JsonDocument.ParseAsync(
            responseStream, cancellationToken: TestContext.Current.CancellationToken);
        var result = document.RootElement;
        Assert.Equal("dml.rollback_outcome_unknown", result.GetProperty("code").GetString());
        Assert.Equal("outcome_unknown", result.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, result.GetProperty("committed").ValueKind);
        Assert.False(result.GetProperty("retryable").GetBoolean());
        Assert.Contains("could not be confirmed rolled back", result.GetProperty("error").GetString(),
            StringComparison.OrdinalIgnoreCase);
        Assert.False(result.TryGetProperty("detail", out var detail) &&
                     detail.ValueKind == JsonValueKind.String);
    }

    [Theory]
    [InlineData(400)]
    [InlineData(409)]
    [InlineData(500)]
    public async Task AdminException_UsesSafeContractAndDoesNotLogRawException(int status)
    {
        const string secret = "fixture-only-secret-in-provider-exception";
        Exception error = status switch
        {
            400 => new ArgumentException(secret),
            409 => new InvalidOperationException(secret),
            _ => new IOException(secret)
        };
        var http = new DefaultHttpContext();
        var logger = new RecordingLogger<HsSqlAgentExceptionFilter>();
        var context = new ExceptionContext(new ActionContext(http, new RouteData(), new ActionDescriptor()), [])
        {
            Exception = error
        };
        await new HsSqlAgentExceptionFilter(logger).OnExceptionAsync(context);
        Assert.True(context.ExceptionHandled);
        var result = Assert.IsType<ObjectResult>(context.Result);
        Assert.Equal(status, result.StatusCode);
        var json = JsonSerializer.Serialize(result.Value);
        Assert.DoesNotContain(secret, json, StringComparison.Ordinal);
        Assert.DoesNotContain(error.GetType().Name, json, StringComparison.Ordinal);
        Assert.Contains("traceId", json, StringComparison.Ordinal);
        var entry = Assert.Single(logger.Entries);
        Assert.Null(entry.Exception);
        Assert.DoesNotContain(secret, entry.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(secret, JsonSerializer.Serialize(entry.Properties), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AdminCommitOutcomeUnknown_PreservesNonRetryableContract()
    {
        var http = new DefaultHttpContext();
        var context = new ExceptionContext(new ActionContext(http, new RouteData(), new ActionDescriptor()), [])
        {
            Exception = new DmlCommitOutcomeUnknownException(new IOException("fixture-only-provider-detail"))
        };
        await new HsSqlAgentExceptionFilter(NullLogger<HsSqlAgentExceptionFilter>.Instance).OnExceptionAsync(context);
        var result = Assert.IsType<ObjectResult>(context.Result);
        Assert.Equal(500, result.StatusCode);
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(result.Value));
        Assert.Equal("dml.commit_outcome_unknown", document.RootElement.GetProperty("code").GetString());
        Assert.False(document.RootElement.GetProperty("retryable").GetBoolean());
        Assert.DoesNotContain("fixture-only-provider-detail", document.RootElement.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task OrdinaryInvalidOperation_KeepsLegacyErrorShape()
    {
        var environment = new Mock<IWebHostEnvironment>();
        environment.SetupGet(x => x.EnvironmentName).Returns("Production");
        using var services = new ServiceCollection()
            .AddSingleton(environment.Object)
            .BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        using var stream = new MemoryStream();
        context.Response.Body = stream;
        var handler = new GlobalExceptionHandler(Mock.Of<ILogger<GlobalExceptionHandler>>());

        Assert.True(await handler.TryHandleAsync(
            context, new InvalidOperationException("ordinary conflict"),
            TestContext.Current.CancellationToken));
        Assert.Equal(StatusCodes.Status409Conflict, context.Response.StatusCode);
        stream.Position = 0;
        using var document = await JsonDocument.ParseAsync(
            stream, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("Request cannot be completed in its current state.", document.RootElement.GetProperty("error").GetString());
        Assert.False(document.RootElement.TryGetProperty("status", out _));
        Assert.False(document.RootElement.TryGetProperty("code", out _));
        Assert.False(document.RootElement.TryGetProperty("retryable", out _));
    }
    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<(string Message, Exception? Exception, KeyValuePair<string, object?>[] Properties)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var properties = state is IEnumerable<KeyValuePair<string, object?>> values
                ? values.ToArray() : [];
            Entries.Add((formatter(state, exception), exception, properties));
        }
    }
}
