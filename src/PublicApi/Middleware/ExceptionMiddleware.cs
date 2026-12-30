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
        else if (exception is BillingException billingException)
        {
            // Billing messages are caller-safe by construction (no provider internals, no secrets).
            context.Response.StatusCode = MapBillingStatus(billingException);
            if (billingException is BillingProviderException { Kind: BillingFailureKind.Throttled })
            {
                context.Response.Headers.RetryAfter = "5";
            }
            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = context.Response.StatusCode,
                Message = billingException.Message
            }.ToString());
        }
        else if (exception is BadHttpRequestException badRequest)
        {
            context.Response.StatusCode = badRequest.StatusCode;
            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = context.Response.StatusCode,
                Message = "The request is malformed."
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

    private static int MapBillingStatus(BillingException exception) => exception switch
    {
        BillingValidationException => StatusCodes.Status400BadRequest,
        BillingNotFoundException => StatusCodes.Status404NotFound,
        BillingConflictException => StatusCodes.Status409Conflict,
        // The provider rejected the caller's request: hand back a status the caller can act on.
        BillingProviderException { Kind: BillingFailureKind.Rejected, ProviderStatusCode: 404 } => StatusCodes.Status404NotFound,
        BillingProviderException { Kind: BillingFailureKind.Rejected } => StatusCodes.Status422UnprocessableEntity,
        // Our credentials or our quota — the caller did nothing wrong.
        BillingProviderException { Kind: BillingFailureKind.Misconfigured } => StatusCodes.Status502BadGateway,
        BillingProviderException { Kind: BillingFailureKind.Throttled } => StatusCodes.Status503ServiceUnavailable,
        BillingProviderException { Kind: BillingFailureKind.Timeout } => StatusCodes.Status504GatewayTimeout,
        _ => StatusCodes.Status502BadGateway,
    };
}
