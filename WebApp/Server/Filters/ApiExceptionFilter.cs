using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Server.Filters;

/// <summary>
/// Global exception filter for API controllers to eliminate repetitive try/catch 500 boilerplate.
/// Never returns raw exception messages outside Development (they can embed upstream URLs / API keys).
/// </summary>
public sealed partial class ApiExceptionFilter : IExceptionFilter
{
    private readonly ILogger<ApiExceptionFilter> _logger;
    private readonly IHostEnvironment _env;

    public ApiExceptionFilter(ILogger<ApiExceptionFilter> logger, IHostEnvironment env)
    {
        _logger = logger;
        _env = env;
    }

    [GeneratedRegex(@"(?i)(api_?key|apikey|token|secret|key|password|access_token)=[^&\s""']+")]
    private static partial Regex SecretQueryRegex();

    public static string Redact(string? text) =>
        string.IsNullOrEmpty(text) ? string.Empty : SecretQueryRegex().Replace(text, "$1=[REDACTED]");

    public void OnException(ExceptionContext context)
    {
        var actionName = context.ActionDescriptor.DisplayName ?? "UnknownAction";
        _logger.LogError("Unhandled exception in {ActionName}: {Type}: {Message}",
            actionName, context.Exception.GetType().Name, Redact(context.Exception.Message));

        var message = _env.IsDevelopment()
            ? Redact(context.Exception.Message)
            : "An internal server error occurred.";

        context.Result = new ObjectResult(new { error = message })
        {
            StatusCode = StatusCodes.Status500InternalServerError
        };
        context.ExceptionHandled = true;
    }
}
