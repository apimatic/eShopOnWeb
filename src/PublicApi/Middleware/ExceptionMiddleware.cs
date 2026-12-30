using System;
using System.Net;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Billing;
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
            // BillingException messages are caller-safe by construction (no provider internals, no personal data).
            context.Response.StatusCode = StatusCodeFor(billingException.Kind);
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

    /// <summary>One mapping from billing failure kind to HTTP status, used by every subscription endpoint.</summary>
    internal static int StatusCodeFor(BillingErrorKind kind) => kind switch
    {
        BillingErrorKind.InvalidRequest => StatusCodes.Status400BadRequest,
        BillingErrorKind.NotFound => StatusCodes.Status404NotFound,
        BillingErrorKind.Conflict => StatusCodes.Status409Conflict,
        BillingErrorKind.Rejected => StatusCodes.Status422UnprocessableEntity,
        BillingErrorKind.ProviderUnavailable => StatusCodes.Status502BadGateway,
        BillingErrorKind.OutcomeUnknown => StatusCodes.Status504GatewayTimeout,
        _ => StatusCodes.Status500InternalServerError,
    };
}
