using System;
using System.Net;
using System.Text.Json;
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

        if (exception is BillingException billingException)
        {
            context.Response.StatusCode = StatusCodeFor(billingException.Kind);
            await context.Response.WriteAsync(JsonSerializer.Serialize(new
            {
                StatusCode = context.Response.StatusCode,
                // BillingException messages are written to be caller-safe.
                Message = billingException.Message,
                Kind = billingException.Kind.ToString(),
                Details = billingException.Details,
            }));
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

    /// <summary>One mapping from billing failure kind to HTTP status, shared by every subscription endpoint.</summary>
    internal static int StatusCodeFor(BillingFailureKind kind) => kind switch
    {
        BillingFailureKind.InvalidRequest => StatusCodes.Status400BadRequest,
        BillingFailureKind.NotFound => StatusCodes.Status404NotFound,
        BillingFailureKind.Conflict => StatusCodes.Status409Conflict,
        BillingFailureKind.Rejected => StatusCodes.Status422UnprocessableEntity,
        BillingFailureKind.ProviderUnavailable => StatusCodes.Status502BadGateway,
        BillingFailureKind.OutcomeUnknown => StatusCodes.Status503ServiceUnavailable,
        BillingFailureKind.Timeout => StatusCodes.Status504GatewayTimeout,
        _ => StatusCodes.Status500InternalServerError,
    };
}
