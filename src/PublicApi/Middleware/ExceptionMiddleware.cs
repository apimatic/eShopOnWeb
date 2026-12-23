using System;
using System.Globalization;
using System.Net;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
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

        if (exception is DuplicateException duplicationException)
        {
            context.Response.StatusCode = (int)HttpStatusCode.Conflict;
            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = context.Response.StatusCode,
                Message = duplicationException.Message
            }.ToString());
        }
        else if (TryMapBillingException(context, exception, out var statusCode, out var message))
        {
            context.Response.StatusCode = (int)statusCode;
            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = context.Response.StatusCode,
                Message = message
            }.ToString());
        }
        else
        {
            context.Response.StatusCode = (int)HttpStatusCode.InternalServerError;
            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = context.Response.StatusCode,
                Message = exception.Message
            }.ToString());
        }
    }

    private bool TryMapBillingException(HttpContext context, Exception exception,
        out HttpStatusCode statusCode, out string message)
    {
        message = exception.Message;

        switch (exception)
        {
            case SubscriptionPlanNotFoundException:
                statusCode = HttpStatusCode.NotFound;
                return true;

            case SubscriptionConflictException:
                statusCode = HttpStatusCode.Conflict;
                return true;

            case BillingRejectedException:
                statusCode = HttpStatusCode.UnprocessableEntity;
                return true;

            case BillingNotConfiguredException:
                // Which setting is wrong is for operators, not callers.
                _logger.LogError("Subscription billing is not configured: {Reason}", exception.Message);
                statusCode = HttpStatusCode.ServiceUnavailable;
                message = "Subscription billing is not available";
                return true;

            case BillingUnavailableException unavailable:
                _logger.LogError(exception, "Subscription billing is unavailable");
                if (unavailable.RetryAfter is { } retryAfter)
                {
                    context.Response.Headers.RetryAfter =
                        Math.Ceiling(retryAfter.TotalSeconds).ToString(CultureInfo.InvariantCulture);
                }
                statusCode = HttpStatusCode.ServiceUnavailable;
                return true;

            default:
                statusCode = default;
                return false;
        }
    }
}
