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

    // Billing provider failures map to fixed, caller-safe messages. A provider 401 or 403 becomes a 502, so it
    // is never mistaken for a problem with the caller's own token.
    private static bool TryMapSubscriptionError(Exception exception, out HttpStatusCode status, out string message)
    {
        message = exception.Message;
        switch (exception)
        {
            case PlanNotFoundException:
                status = HttpStatusCode.NotFound;
                return true;
            case SubscriptionInProgressException:
                status = HttpStatusCode.Conflict;
                return true;
            case BillingException billing:
                status = billing.Kind switch
                {
                    BillingErrorKind.Rejected => HttpStatusCode.UnprocessableEntity,
                    BillingErrorKind.ProviderFailure => HttpStatusCode.BadGateway,
                    _ => HttpStatusCode.ServiceUnavailable
                };
                if (billing.Errors.Count > 0)
                {
                    message = $"{billing.Message} {string.Join(" ", billing.Errors)}";
                }
                return true;
            default:
                status = default;
                return false;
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
        else if (TryMapSubscriptionError(exception, out var status, out var message))
        {
            context.Response.StatusCode = (int)status;
            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = context.Response.StatusCode,
                Message = message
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
