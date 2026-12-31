using System;
using System.Globalization;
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

        if (exception is BillingException billingException)
        {
            await HandleBillingExceptionAsync(context, billingException);
        }
        else if (exception is BadHttpRequestException badRequest)
        {
            context.Response.StatusCode = badRequest.StatusCode;
            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = context.Response.StatusCode,
                Message = badRequest.Message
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

    private static async Task HandleBillingExceptionAsync(HttpContext context, BillingException exception)
    {
        var status = exception switch
        {
            UnknownSubscriberException => HttpStatusCode.Unauthorized,
            SubscriptionPlanNotFoundException => HttpStatusCode.NotFound,
            SubscriptionInProgressException or BillingDuplicateRequestException => HttpStatusCode.Conflict,
            BillingRejectedException => HttpStatusCode.UnprocessableEntity,
            BillingNotConfiguredException => HttpStatusCode.ServiceUnavailable,
            BillingUnavailableException { IsThrottled: true } => HttpStatusCode.ServiceUnavailable,
            BillingUnavailableException { IsTimeout: true } => HttpStatusCode.GatewayTimeout,
            _ => HttpStatusCode.BadGateway
        };

        if (exception is BillingUnavailableException { IsThrottled: true } throttled)
        {
            var seconds = (int)(throttled.RetryAfter ?? TimeSpan.FromMinutes(1)).TotalSeconds;
            context.Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
        }

        context.Response.StatusCode = (int)status;
        await context.Response.WriteAsync(new ErrorDetails()
        {
            StatusCode = context.Response.StatusCode,
            Message = exception.Message
        }.ToString());
    }
}
