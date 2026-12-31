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
        else if (exception is BillingException billingException)
        {
            await HandleBillingExceptionAsync(context, billingException);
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

    private async Task HandleBillingExceptionAsync(HttpContext context, BillingException exception)
    {
        var (status, message) = exception switch
        {
            SubscriptionPlanNotFoundException => (HttpStatusCode.NotFound, exception.Message),
            SubscriptionInProgressException => (HttpStatusCode.Conflict, exception.Message),
            BillingRejectedException => (HttpStatusCode.UnprocessableEntity, exception.Message),
            BillingUnavailableException { RateLimited: true } => (HttpStatusCode.ServiceUnavailable,
                "Billing is busy. Please try again later."),
            BillingUnavailableException => (HttpStatusCode.BadGateway,
                "Billing is temporarily unavailable. Please try again."),
            // Configuration problems: the detail is for operators, not for callers.
            _ => (HttpStatusCode.ServiceUnavailable, "Billing is not available.")
        };

        if (status is HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable)
        {
            _logger.LogError(exception, "Billing request failed: {Reason}", exception.Message);
        }

        if (exception is BillingUnavailableException { RetryAfter: { } retryAfter })
        {
            context.Response.Headers.RetryAfter =
                ((int)Math.Ceiling(retryAfter.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
        }

        context.Response.StatusCode = (int)status;
        await context.Response.WriteAsync(new ErrorDetails()
        {
            StatusCode = context.Response.StatusCode,
            Message = message
        }.ToString());
    }
}
