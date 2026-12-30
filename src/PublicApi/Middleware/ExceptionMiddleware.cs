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

        if (exception is SubscriptionBillingException billingException)
        {
            // The message is caller-safe by construction; the provider's exception stays server-side.
            context.Response.StatusCode = billingException.Kind switch
            {
                BillingFailureKind.InvalidRequest => (int)HttpStatusCode.BadRequest,
                BillingFailureKind.NotFound => (int)HttpStatusCode.NotFound,
                BillingFailureKind.Conflict => (int)HttpStatusCode.Conflict,
                BillingFailureKind.Rejected => (int)HttpStatusCode.UnprocessableEntity,
                BillingFailureKind.RateLimited => (int)HttpStatusCode.ServiceUnavailable,
                BillingFailureKind.Timeout => (int)HttpStatusCode.GatewayTimeout,
                _ => (int)HttpStatusCode.BadGateway,
            };
            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = context.Response.StatusCode,
                Message = billingException.Message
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
}
