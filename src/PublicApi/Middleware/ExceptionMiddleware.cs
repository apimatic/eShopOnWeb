using System;
using System.Net;
using System.Text.Json;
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

    /// <summary>One mapping from billing failure kind to HTTP status, for every subscription endpoint.</summary>
    internal static int StatusCodeFor(BillingErrorKind kind) => kind switch
    {
        BillingErrorKind.InvalidRequest => StatusCodes.Status400BadRequest,
        BillingErrorKind.NotFound => StatusCodes.Status404NotFound,
        BillingErrorKind.Conflict => StatusCodes.Status409Conflict,
        BillingErrorKind.Rejected => StatusCodes.Status422UnprocessableEntity,
        BillingErrorKind.TryAgainLater => StatusCodes.Status503ServiceUnavailable,
        BillingErrorKind.Timeout => StatusCodes.Status504GatewayTimeout,
        BillingErrorKind.OutcomeUnknown => StatusCodes.Status504GatewayTimeout,
        _ => StatusCodes.Status502BadGateway,
    };

    private async Task HandleExceptionAsync(HttpContext context, Exception exception)
    {
        context.Response.ContentType = "application/json";

        if (exception is SubscriptionBillingException billingException)
        {
            context.Response.StatusCode = StatusCodeFor(billingException.Kind);
            await context.Response.WriteAsync(JsonSerializer.Serialize(new
            {
                statusCode = context.Response.StatusCode,
                message = billingException.Message,
                errors = billingException.Details,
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
}
