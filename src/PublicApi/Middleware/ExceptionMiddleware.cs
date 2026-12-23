using System;
using System.Net;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.Middleware;

public class ExceptionMiddleware
{
    private const string BillingRetryAfterSeconds = "5";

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
        else if (exception is SubscriptionPlanNotFoundException or SubscriptionPlanNotSupportedException)
        {
            // The caller named a plan this shop does not offer, or one this API cannot sell.
            context.Response.StatusCode = exception is SubscriptionPlanNotFoundException
                ? (int)HttpStatusCode.BadRequest
                : (int)HttpStatusCode.UnprocessableEntity;
            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = context.Response.StatusCode,
                Message = exception.Message
            }.ToString());
        }
        else if (exception is BillingProviderException billingException)
        {
            // The one place a billing failure becomes an HTTP status. BillingProviderException messages
            // are written to be shown to callers; the provider's own detail stays in the logs.
            context.Response.StatusCode = (int)MapBillingFailure(billingException.Kind);
            if (context.Response.StatusCode is (int)HttpStatusCode.ServiceUnavailable or (int)HttpStatusCode.GatewayTimeout)
            {
                context.Response.Headers.RetryAfter = BillingRetryAfterSeconds;
            }

            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = context.Response.StatusCode,
                Message = billingException.Message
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

    private static HttpStatusCode MapBillingFailure(BillingFailureKind kind) => kind switch
    {
        // The provider refused what the caller asked for: theirs to fix.
        BillingFailureKind.Rejected => HttpStatusCode.UnprocessableEntity,
        // The provider is down, unreachable or throttling this application: not the caller's fault.
        BillingFailureKind.Unavailable => HttpStatusCode.ServiceUnavailable,
        BillingFailureKind.Timeout => HttpStatusCode.GatewayTimeout,
        // Our credentials or catalog settings are wrong, or the provider answered with something
        // unreadable. Never passed through as the caller's 401/404.
        BillingFailureKind.Misconfigured => HttpStatusCode.BadGateway,
        BillingFailureKind.InvalidResponse => HttpStatusCode.BadGateway,
        _ => HttpStatusCode.BadGateway
    };
}
