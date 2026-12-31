using System;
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

        var (statusCode, message) = exception switch
        {
            // Unreadable request bodies; thrown rather than answered directly in Development.
            BadHttpRequestException badRequest => ((HttpStatusCode)badRequest.StatusCode, badRequest.Message),
            DuplicateException => (HttpStatusCode.Conflict, exception.Message),
            SubscriptionPlanNotFoundException => (HttpStatusCode.NotFound, exception.Message),
            BillingRejectedException => (HttpStatusCode.UnprocessableEntity, exception.Message),
            PaymentMethodRequiredException => (HttpStatusCode.UnprocessableEntity, exception.Message),
            BillingUnavailableException => (HttpStatusCode.ServiceUnavailable, exception.Message),
            // The detail names settings and credentials, so it goes to the log, not to the caller.
            BillingConfigurationException => (HttpStatusCode.ServiceUnavailable, "Subscription billing is not available."),
            _ => (HttpStatusCode.InternalServerError, exception.Message)
        };

        if (exception is BillingConfigurationException)
        {
            _logger.LogError("Subscription billing is misconfigured: {Message}", exception.Message);
        }
        if (exception is BillingUnavailableException { RetryAfter: { } retryAfter })
        {
            context.Response.Headers.RetryAfter = ((int)Math.Ceiling(retryAfter.TotalSeconds)).ToString();
        }

        context.Response.StatusCode = (int)statusCode;
        await context.Response.WriteAsync(new ErrorDetails()
        {
            StatusCode = context.Response.StatusCode,
            Message = message
        }.ToString());
    }
}
