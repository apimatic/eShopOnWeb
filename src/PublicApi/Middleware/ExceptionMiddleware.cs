using System;
using System.Net;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.Middleware;

public class ExceptionMiddleware
{
    // Hint for clients (and well-behaved retry policies) on billing outages.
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
        else if (exception is SubscriptionPlanNotFoundException or BillingRequestRejectedException
                 or BillingUnavailableException or BadHttpRequestException)
        {
            context.Response.StatusCode = exception switch
            {
                SubscriptionPlanNotFoundException => (int)HttpStatusCode.NotFound,
                BillingRequestRejectedException => (int)HttpStatusCode.UnprocessableEntity,
                BadHttpRequestException badRequest => badRequest.StatusCode,
                _ => (int)HttpStatusCode.ServiceUnavailable
            };

            if (exception is BillingUnavailableException and not BillingNotConfiguredException)
            {
                context.Response.Headers.RetryAfter = BillingRetryAfterSeconds;
            }

            // The billing exception types carry messages written for API callers. The framework's
            // own binding failures describe handler internals, so those get a neutral message.
            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = context.Response.StatusCode,
                Message = exception is BadHttpRequestException { StatusCode: StatusCodes.Status400BadRequest }
                    ? "The request body is missing or is not valid JSON."
                    : exception.Message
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
