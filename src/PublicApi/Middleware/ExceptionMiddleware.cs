using System;
using System.Net;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Middleware;

public class ExceptionMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ILogger<ExceptionMiddleware> _logger;

    public ExceptionMiddleware(RequestDelegate next, ILogger<ExceptionMiddleware> logger)
    {
        _next = next;
        _logger = logger;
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
            await WriteErrorAsync(context, duplicationException.Message);
        }
        else if (exception is SubscriptionBillingException billingException)
        {
            context.Response.StatusCode = MapStatusCode(billingException.Kind);
            _logger.LogWarning(
                billingException,
                "Subscription billing request failed with {ErrorKind} and HTTP status {StatusCode}.",
                billingException.Kind,
                context.Response.StatusCode);
            await WriteErrorAsync(context, billingException.Message);
        }
        else
        {
            context.Response.StatusCode = (int)HttpStatusCode.InternalServerError;
            _logger.LogError(exception, "Unhandled exception processing request.");
            await WriteErrorAsync(context, exception.Message);
        }
    }

    private static async Task WriteErrorAsync(HttpContext context, string message)
    {
        await context.Response.WriteAsync(new ErrorDetails
        {
            StatusCode = context.Response.StatusCode,
            Message = message
        }.ToString());
    }

    private static int MapStatusCode(SubscriptionBillingErrorKind errorKind)
    {
        return errorKind switch
        {
            SubscriptionBillingErrorKind.Configuration => (int)HttpStatusCode.ServiceUnavailable,
            SubscriptionBillingErrorKind.Validation => (int)HttpStatusCode.BadRequest,
            SubscriptionBillingErrorKind.NotFound => (int)HttpStatusCode.NotFound,
            SubscriptionBillingErrorKind.Conflict => (int)HttpStatusCode.Conflict,
            SubscriptionBillingErrorKind.Unprocessable => (int)HttpStatusCode.UnprocessableEntity,
            _ => (int)HttpStatusCode.BadGateway
        };
    }
}
