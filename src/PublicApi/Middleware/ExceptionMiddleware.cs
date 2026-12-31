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

        if (exception is BadHttpRequestException badRequest)
        {
            // An unreadable request is the caller's error (for example malformed JSON).
            await WriteAsync(context, (HttpStatusCode)badRequest.StatusCode, badRequest.Message);
        }
        else if (exception is SubscriptionPlanNotFoundException)
        {
            await WriteAsync(context, HttpStatusCode.NotFound, exception.Message);
        }
        else if (exception is SubscriptionBillingException billingException)
        {
            var status = billingException.Failure switch
            {
                BillingFailure.Rejected => HttpStatusCode.UnprocessableEntity,
                BillingFailure.UnexpectedResponse => HttpStatusCode.BadGateway,
                _ => HttpStatusCode.ServiceUnavailable
            };
            if (billingException.Failure == BillingFailure.Unavailable)
            {
                context.Response.Headers.RetryAfter = "5";
            }
            await WriteAsync(context, status, billingException.Message);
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

    private static Task WriteAsync(HttpContext context, HttpStatusCode status, string message)
    {
        context.Response.StatusCode = (int)status;
        return context.Response.WriteAsync(new ErrorDetails()
        {
            StatusCode = context.Response.StatusCode,
            Message = message
        }.ToString());
    }
}
