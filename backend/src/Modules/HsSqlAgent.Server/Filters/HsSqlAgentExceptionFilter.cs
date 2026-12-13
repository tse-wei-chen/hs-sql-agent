using HsSqlAgent.Server.Middleware;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace HsSqlAgent.Server.Filters;

/// <summary>
/// Converts unhandled exceptions from HsSqlAgent MVC actions without installing a host-wide
/// IExceptionHandler. Exceptions raised by the host application's controllers are untouched.
/// </summary>
internal sealed class HsSqlAgentExceptionFilter(ILogger<HsSqlAgentExceptionFilter> logger) : IAsyncExceptionFilter
{
    public Task OnExceptionAsync(ExceptionContext context)
    {
        var (statusCode, response) = GlobalExceptionHandler.CreateSafeResponse(
            context.HttpContext, context.Exception, logger);
        context.HttpContext.Response.Headers.CacheControl = "no-store";
        context.Result = new ObjectResult(response) { StatusCode = statusCode };
        context.ExceptionHandled = true;
        return Task.CompletedTask;
    }
}
