using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Server.Filters;

/// <summary>
/// Global exception filter for API controllers to eliminate repetitive try/catch 500 boilerplate.
/// </summary>
public sealed class ApiExceptionFilter : IExceptionFilter
{
    private readonly ILogger<ApiExceptionFilter> _logger;

    public ApiExceptionFilter(ILogger<ApiExceptionFilter> logger)
    {
        _logger = logger;
    }

    public void OnException(ExceptionContext context)
    {
        var actionName = context.ActionDescriptor.DisplayName ?? "UnknownAction";
        _logger.LogError(context.Exception, "Unhandled exception in {ActionName}", actionName);

        context.Result = new ObjectResult(new { error = context.Exception.Message })
        {
            StatusCode = StatusCodes.Status500InternalServerError
        };
        context.ExceptionHandled = true;
    }
}
