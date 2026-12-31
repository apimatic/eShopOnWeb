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

        if (exception is DuplicateException duplicationException)
        {
            context.Response.StatusCode = (int)HttpStatusCode.Conflict;
            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = context.Response.StatusCode,
                Message = duplicationException.Message
            }.ToString());
        }
        else if (GetBillingOrRequestError(exception) is { } error)
        {
            context.Response.StatusCode = (int)error.StatusCode;
            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = context.Response.StatusCode,
                Message = error.Message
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

    private static (HttpStatusCode StatusCode, string Message)? GetBillingOrRequestError(Exception exception) => exception switch
    {
        SubscriptionPlanNotFoundException => (HttpStatusCode.NotFound, exception.Message),
        BillingRejectedException => (HttpStatusCode.UnprocessableEntity, exception.Message),
        // The details are for the logs, not for the caller. Subscribing is idempotent, so trying again is safe.
        BillingUnavailableException => (HttpStatusCode.ServiceUnavailable, "Subscription billing is temporarily unavailable. Please try again later."),
        // Raised by endpoints for invalid input and, in Development, by the framework for malformed bodies.
        BadHttpRequestException badRequest => ((HttpStatusCode)badRequest.StatusCode, badRequest.Message),
        _ => null
    };
}
