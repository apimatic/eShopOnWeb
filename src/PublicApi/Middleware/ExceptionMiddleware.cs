using System;
using System.Net;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.Middleware;

public class ExceptionMiddleware
{
    private readonly RequestDelegate _next;

    public ExceptionMiddleware(RequestDelegate next)
    {
        _next = next;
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

        if (TryMapSubscriptionError(exception, out var status, out var message))
        {
            if (exception is BillingUnavailableException { RetryAfter: { } retryAfter })
            {
                context.Response.Headers.RetryAfter = ((int)Math.Ceiling(retryAfter.TotalSeconds)).ToString();
            }

            context.Response.StatusCode = (int)status;
            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = context.Response.StatusCode,
                Message = message
            }.ToString());
        }
        else if (exception is DuplicateException duplicationException)
        {
            context.Response.StatusCode = (int)HttpStatusCode.Conflict;
            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = context.Response.StatusCode,
                Message = duplicationException.Message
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

    private static bool TryMapSubscriptionError(Exception exception, out HttpStatusCode status, out string message)
    {
        (status, message) = exception switch
        {
            SubscriptionPlanNotFoundException => (HttpStatusCode.NotFound, exception.Message),
            BillingRejectedException or PaymentMethodRequiredException =>
                (HttpStatusCode.UnprocessableEntity, exception.Message),
            // The detail names settings and belongs in the log, not in a response to a shopper.
            BillingConfigurationException => (HttpStatusCode.ServiceUnavailable,
                "Subscription billing is currently unavailable."),
            BillingUnavailableException => (HttpStatusCode.ServiceUnavailable,
                exception.Message + " Please try again."),
            // An unreadable request body, which Development surfaces as an exception.
            BadHttpRequestException badRequest => ((HttpStatusCode)badRequest.StatusCode, badRequest.Message),
            _ => (default(HttpStatusCode), string.Empty)
        };

        return status != default;
    }
}
