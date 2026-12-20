using System;
using System.Net;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.PublicApi.SubscriptionBilling;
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
            _logger.LogError(ex, "Unhandled error on {Method} {Path}", httpContext.Request.Method, httpContext.Request.Path);
            await HandleExceptionAsync(httpContext, ex);
        }
    }

    private async Task HandleExceptionAsync(HttpContext context, Exception exception)
    {
        context.Response.ContentType = "application/json";

        if (exception is DuplicateException duplicationException)
        {
            await WriteErrorAsync(context, HttpStatusCode.Conflict, duplicationException.Message);
        }
        else if (exception is SubscriptionRequestException requestException)
        {
            await WriteErrorAsync(context, HttpStatusCode.BadRequest, requestException.Message);
        }
        else if (exception is SubscriptionConflictException conflictException)
        {
            await WriteErrorAsync(context, HttpStatusCode.Conflict, conflictException.Message);
        }
        else if (exception is MaxioProviderException providerException)
        {
            // Provider messages are already caller-safe; provider bodies stay in logs.
            var status = providerException.Kind switch
            {
                ProviderFailureKind.NotFound => HttpStatusCode.NotFound,
                ProviderFailureKind.InvalidRequest => HttpStatusCode.BadRequest,
                ProviderFailureKind.Unavailable => HttpStatusCode.ServiceUnavailable,
                _ => HttpStatusCode.BadGateway
            };
            await WriteErrorAsync(context, status, providerException.Message);
        }
        else
        {
            await WriteErrorAsync(context, HttpStatusCode.InternalServerError, exception.Message);
        }
    }

    private static async Task WriteErrorAsync(HttpContext context, HttpStatusCode status, string message)
    {
        context.Response.StatusCode = (int)status;
        await context.Response.WriteAsync(new ErrorDetails()
        {
            StatusCode = context.Response.StatusCode,
            Message = message
        }.ToString());
    }
}
