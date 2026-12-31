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
        else if (MapToStatusCode(exception) is { } statusCode)
        {
            context.Response.StatusCode = (int)statusCode;
            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = context.Response.StatusCode,
                Message = exception.Message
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

    private static HttpStatusCode? MapToStatusCode(Exception exception) => exception switch
    {
        SubscriptionPlanNotFoundException => HttpStatusCode.NotFound,
        SubscriptionNotAllowedException => HttpStatusCode.UnprocessableEntity,
        BillingProviderException { Failure: BillingFailure.Rejected } => HttpStatusCode.UnprocessableEntity,
        BillingProviderException { Failure: BillingFailure.Throttled } => HttpStatusCode.ServiceUnavailable,
        // Including our own credentials being refused: a 401 would tell the caller to log in again.
        BillingProviderException => HttpStatusCode.BadGateway,
        // An unreadable request body. Outside Development the framework answers this one itself.
        BadHttpRequestException badRequest => (HttpStatusCode)badRequest.StatusCode,
        _ => null
    };
}
