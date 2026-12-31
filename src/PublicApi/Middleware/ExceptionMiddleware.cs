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
        else if (exception is BadHttpRequestException badRequestException)
        {
            // Unreadable request bodies surface as exceptions in Development.
            context.Response.StatusCode = badRequestException.StatusCode;
            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = context.Response.StatusCode,
                Message = badRequestException.Message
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
        // Configuration and upstream faults are logged in full but not described to the caller.
        var (status, message) = exception.Kind switch
        {
            BillingErrorKind.PlanNotFound => (HttpStatusCode.NotFound, exception.Message),
            BillingErrorKind.Rejected => (HttpStatusCode.UnprocessableEntity, exception.Message),
            BillingErrorKind.Misconfigured => (HttpStatusCode.ServiceUnavailable,
                "Subscription billing is not available."),
            BillingErrorKind.Unavailable => (HttpStatusCode.ServiceUnavailable,
                "The billing system is not responding. It is safe to try again shortly."),
            _ => (HttpStatusCode.BadGateway, "The billing system returned an unexpected response.")
        };

        if (status >= HttpStatusCode.InternalServerError)
        {
            _logger.LogError(exception, "Subscription billing failed: {Reason}", exception.Message);
        }
        if (exception.Kind == BillingErrorKind.Unavailable)
        {
            context.Response.Headers.RetryAfter = "10";
        }

        context.Response.StatusCode = (int)status;
        await context.Response.WriteAsync(new ErrorDetails()
        {
            StatusCode = context.Response.StatusCode,
            Message = message
        }.ToString());
    }
}
