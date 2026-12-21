using System;
using System.Net;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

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
        else if (exception is MaxioApiException maxioApiException)
        {
            // Upstream Maxio API failures: meaningful 404/422 responses pass through;
            // everything else (auth, rate limits, upstream 5xx, transport) surfaces as 502.
            var maxioStatusCode = maxioApiException.HttpStatus switch
            {
                404 => (int)HttpStatusCode.NotFound,
                422 => (int)HttpStatusCode.UnprocessableEntity,
                _ => (int)HttpStatusCode.BadGateway
            };

            context.Response.StatusCode = maxioStatusCode;
            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = maxioStatusCode,
                Message = maxioApiException.Message
            }.ToString());
        }
        else if (exception is SubscriptionBillingException subscriptionBillingException)
        {
            // Domain-level billing validation failures carry their own status code.
            context.Response.StatusCode = subscriptionBillingException.StatusCode;
            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = subscriptionBillingException.StatusCode,
                Message = subscriptionBillingException.Message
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
