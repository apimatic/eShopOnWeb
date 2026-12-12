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

        if (exception is BillingException billingException)
        {
            var (status, message) = MapBillingFailure(billingException);
            context.Response.StatusCode = status;
            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = status,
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

    /// <summary>
    /// Billing failures → caller-facing status. Caller mistakes keep a 4xx they can act on; our own
    /// credentials/configuration and provider outages are never presented as the caller's fault.
    /// Messages are the caller-safe ones carried by <see cref="BillingException"/>.
    /// </summary>
    internal static (int Status, string Message) MapBillingFailure(BillingException exception) => exception switch
    {
        UnknownSubscriptionPlanException e => ((int)HttpStatusCode.BadRequest, e.Message),
        BillingProviderException { Kind: BillingFailureKind.Rejected } e => ((int)HttpStatusCode.UnprocessableEntity, e.Message),
        BillingProviderException { Kind: BillingFailureKind.Unavailable or BillingFailureKind.OutcomeUnknown } e
            => ((int)HttpStatusCode.ServiceUnavailable, e.Message),
        BillingProviderException { Kind: BillingFailureKind.Misconfigured }
            => ((int)HttpStatusCode.BadGateway, "Subscription billing is temporarily unavailable."),
        _ => ((int)HttpStatusCode.InternalServerError, "Unexpected billing error."),
    };
}
