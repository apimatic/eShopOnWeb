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

        if (GetStatusCode(exception) is { } statusCode)
        {
            context.Response.StatusCode = (int)statusCode;
            if (exception is BillingUnavailableException { Failure: BillingFailure.RateLimited })
            {
                context.Response.Headers.RetryAfter = "60";
            }
            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = context.Response.StatusCode,
                Message = exception.Message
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

    private static HttpStatusCode? GetStatusCode(Exception exception) => exception switch
    {
        SubscriptionPlanNotFoundException => HttpStatusCode.NotFound,
        PaymentMethodRequiredException or BillingRejectedException => HttpStatusCode.UnprocessableEntity,
        BillingUnavailableException { Failure: BillingFailure.Upstream } => HttpStatusCode.BadGateway,
        BillingUnavailableException { Failure: BillingFailure.Timeout } => HttpStatusCode.GatewayTimeout,
        BillingUnavailableException => HttpStatusCode.ServiceUnavailable,
        // Malformed request bodies, which would otherwise be reported as server errors.
        BadHttpRequestException badRequest => (HttpStatusCode)badRequest.StatusCode,
        _ => null
    };
}
