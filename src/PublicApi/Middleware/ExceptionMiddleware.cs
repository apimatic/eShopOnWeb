using System;
using System.Net;
using System.Text.Json;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.PublicApi.Errors;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Middleware;

public class ExceptionMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ILogger<ExceptionMiddleware> _logger;

    public ExceptionMiddleware(RequestDelegate next, ILogger<ExceptionMiddleware> logger)
    {
        _next = next;
        _logger = logger;
    }

    public async Task InvokeAsync(HttpContext httpContext)
    {
        try
        {
            await _next(httpContext);
        }
        catch (Exception ex)
        {
            await HandleExceptionAsync(httpContext, ex);
        }
    }

    private async Task HandleExceptionAsync(HttpContext context, Exception exception)
    {
        context.Response.ContentType = "application/json";

        if (context.Response.HasStarted)
        {
            _logger.LogError(exception, "Unhandled exception after response started");
            return;
        }

        if (exception is AppException appException)
        {
            context.Response.StatusCode = appException.StatusCode;
            if (appException is AppProviderException provider)
            {
                _logger.LogWarning(exception, "Payment provider error {Code} providerStatus={ProviderStatus} debugId={DebugId}",
                    provider.Code, provider.ProviderStatusCode, provider.ProviderDebugId);
            }
            else
            {
                _logger.LogInformation("Request rejected with {Status} {Code}: {Message}", appException.StatusCode, appException.Code, appException.Message);
            }

            await context.Response.WriteAsync(JsonSerializer.Serialize(new
            {
                statusCode = appException.StatusCode,
                code = appException.Code,
                message = appException.Message
            }));
            return;
        }

        if (exception is DuplicateException duplicationException)
        {
            context.Response.StatusCode = (int)HttpStatusCode.Conflict;
            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = context.Response.StatusCode,
                Message = duplicationException.Message
            }.ToString());
            return;
        }

        _logger.LogError(exception, "Unhandled exception");
        context.Response.StatusCode = (int)HttpStatusCode.InternalServerError;
        await context.Response.WriteAsync(JsonSerializer.Serialize(new
        {
            statusCode = context.Response.StatusCode,
            code = "internal_error",
            message = "An unexpected error occurred."
        }));
    }
}
