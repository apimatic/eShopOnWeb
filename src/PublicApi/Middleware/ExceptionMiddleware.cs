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
        else if (exception is BadHttpRequestException badRequest)
        {
            // Unreadable request bodies reach here in Development; they are the caller's error.
            context.Response.StatusCode = badRequest.StatusCode;
            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = context.Response.StatusCode,
                Message = badRequest.Message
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

    private async Task HandleBillingExceptionAsync(HttpContext context, BillingException exception)
    {
        var message = exception.Message;
        HttpStatusCode status;
        switch (exception)
        {
            case PlanNotFoundException:
                status = HttpStatusCode.NotFound;
                break;
            case SubscriptionPendingException:
                status = HttpStatusCode.Conflict;
                break;
            case PaymentMethodRequiredException:
            case BillingRejectedException:
                status = HttpStatusCode.UnprocessableEntity;
                break;
            case BillingUnavailableException unavailable:
                status = HttpStatusCode.ServiceUnavailable;
                if (unavailable.RetryAfter is { } retryAfter)
                {
                    context.Response.Headers.RetryAfter =
                        ((int)Math.Ceiling(retryAfter.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
                }
                _logger.LogError(exception, "Billing is unavailable.");
                break;
            default:
                // Configuration problems: details go to the log, not to the shopper.
                status = HttpStatusCode.ServiceUnavailable;
                _logger.LogError(exception, "Billing is misconfigured.");
                message = "Subscription billing is not available.";
                break;
        }

        context.Response.StatusCode = (int)status;
        await context.Response.WriteAsync(new ErrorDetails()
        {
            StatusCode = context.Response.StatusCode,
            Message = message
        }.ToString());
    }
}
