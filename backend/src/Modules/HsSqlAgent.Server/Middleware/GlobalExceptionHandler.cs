using System.Diagnostics;
using Microsoft.AspNetCore.Diagnostics;
using SqlAgent.Service.Core.Execution;

namespace HsSqlAgent.Server.Middleware;

public class GlobalExceptionHandler(ILogger<GlobalExceptionHandler> logger) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        var (statusCode, response) = CreateSafeResponse(httpContext, exception, logger);
        httpContext.Response.StatusCode = statusCode;
        httpContext.Response.ContentType = "application/json";
        httpContext.Response.Headers.CacheControl = "no-store";
        await httpContext.Response.WriteAsJsonAsync(response, cancellationToken);
        return true;
    }

    // Shared by standalone exception middleware and HsSqlAgent-owned MVC actions.
    // Do not hand raw provider exceptions or messages to either response or ILogger.
    internal static (int StatusCode, object Response) CreateSafeResponse(
        HttpContext httpContext, Exception exception, ILogger logger)
    {
        var statusCode = exception switch
        {
            DmlCommitOutcomeUnknownException or DmlRollbackOutcomeUnknownException =>
                StatusCodes.Status500InternalServerError,
            UnauthorizedAccessException => StatusCodes.Status401Unauthorized,
            ArgumentException => StatusCodes.Status400BadRequest,
            KeyNotFoundException => StatusCodes.Status404NotFound,
            InvalidOperationException => StatusCodes.Status409Conflict,
            _ => StatusCodes.Status500InternalServerError
        };

        // Provider and application exceptions may contain credentials, raw SQL,
        // parameters and connection paths. Keep the HTTP status and legacy JSON
        // fields, but classify them without raw messages, types or stack traces.
        var safeMessage = exception switch
        {
            DmlCommitOutcomeUnknownException =>
                "The DML transaction may already have committed. Do not retry; reconcile database state.",
            DmlRollbackOutcomeUnknownException =>
                "The DML transaction could not be confirmed rolled back. Do not retry; reconcile database state.",
            UnauthorizedAccessException => "Access denied.",
            ArgumentException => "Invalid request.",
            KeyNotFoundException => "Requested resource was not found.",
            InvalidOperationException => "Request cannot be completed in its current state.",
            _ => "Internal server error. Check server diagnostics."
        };
        var unknownCode = exception switch
        {
            DmlCommitOutcomeUnknownException => "dml.commit_outcome_unknown",
            DmlRollbackOutcomeUnknownException => "dml.rollback_outcome_unknown",
            _ => null
        };
        var category = unknownCode is not null ? "outcome_unknown" : statusCode switch
        {
            StatusCodes.Status401Unauthorized => "access_denied",
            StatusCodes.Status400BadRequest => "invalid_request",
            StatusCodes.Status404NotFound => "not_found",
            StatusCodes.Status409Conflict => "conflict",
            _ => "internal_error"
        };
        var traceId = Activity.Current?.Id ?? httpContext.TraceIdentifier;
        logger.LogError("Unhandled HsSqlAgent error: {Category}, HTTP {StatusCode}, trace {TraceId}",
            category, statusCode, traceId);

        object response = unknownCode is not null
            ? new
            {
                error = safeMessage,
                type = category,
                code = unknownCode,
                status = "outcome_unknown",
                committed = (bool?)null,
                retryable = false,
                traceId,
                detail = (string?)null
            }
            : new
            {
                error = safeMessage,
                type = category,
                traceId,
                detail = (string?)null
            };

        return (statusCode, response);
    }
}
