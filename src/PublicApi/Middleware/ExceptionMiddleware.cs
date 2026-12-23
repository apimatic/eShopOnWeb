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

        if (exception is DuplicateException duplicationException)
        {
            context.Response.StatusCode = (int)HttpStatusCode.Conflict;
            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = context.Response.StatusCode,
                Message = duplicationException.Message
            }.ToString());
        }
        else if (exception is SubscriptionBillingException billingException)
        {
            context.Response.StatusCode = (int)GetStatusCode(billingException.Error);
            if (billingException.RetryAfter is { TotalSeconds: > 0 } retryAfter)
            {
                context.Response.Headers.RetryAfter = Math.Ceiling(retryAfter.TotalSeconds).ToString(CultureInfo.InvariantCulture);
            }
            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = context.Response.StatusCode,
                Message = billingException.Message
            }.ToString());
        }
        else if (exception is BadHttpRequestException badRequestException)
        {
            // Malformed or missing request body
            context.Response.StatusCode = badRequestException.StatusCode;
            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = context.Response.StatusCode,
                Message = "The request could not be read."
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

    private static HttpStatusCode GetStatusCode(SubscriptionBillingError error) => error switch
    {
        SubscriptionBillingError.PlanNotFound => HttpStatusCode.NotFound,
        SubscriptionBillingError.PaymentMethodRequired => HttpStatusCode.UnprocessableEntity,
        SubscriptionBillingError.Rejected => HttpStatusCode.UnprocessableEntity,
        SubscriptionBillingError.Unavailable => HttpStatusCode.ServiceUnavailable,
        SubscriptionBillingError.NotConfigured => HttpStatusCode.ServiceUnavailable,
        _ => HttpStatusCode.BadGateway
    };
}
