using System;
using System.Net;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.Middleware;

public class ExceptionMiddleware
{
    // How long clients are told to wait before retrying when the billing provider is unavailable.
    private const string BillingRetryAfterSeconds = "30";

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
        else if (exception is BadHttpRequestException badRequestException)
        {
            // Raised by the framework for a request it cannot bind, e.g. a body that is not JSON.
            await WriteErrorAsync(context, badRequestException.StatusCode, badRequestException.Message);
        }
        else if (exception is SubscriptionPlanNotFoundException)
        {
            await WriteErrorAsync(context, StatusCodes.Status404NotFound, exception.Message);
        }
        else if (exception is BillingRequestRejectedException)
        {
            // The billing provider's reasons are written for the customer, so they are passed on.
            await WriteErrorAsync(context, StatusCodes.Status422UnprocessableEntity, exception.Message);
        }
        else if (exception is SubscriberNotFoundException)
        {
            await WriteErrorAsync(context, StatusCodes.Status401Unauthorized, exception.Message);
        }
        else if (exception is BillingUnavailableException)
        {
            // Details are in the logs; the caller only needs to know it is safe to try again later.
            context.Response.Headers.RetryAfter = BillingRetryAfterSeconds;
            await WriteErrorAsync(context, StatusCodes.Status503ServiceUnavailable, exception.Message);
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

    private static Task WriteErrorAsync(HttpContext context, int statusCode, string message)
    {
        context.Response.StatusCode = statusCode;
        return context.Response.WriteAsync(new ErrorDetails()
        {
            StatusCode = statusCode,
            Message = message
        }.ToString());
    }
}
