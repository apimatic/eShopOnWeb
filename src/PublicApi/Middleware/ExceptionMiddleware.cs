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

        var (status, retryAfterSeconds) = exception switch
        {
            DuplicateException => (HttpStatusCode.Conflict, 0),
            SubscriptionPendingException => (HttpStatusCode.Conflict, 5),
            UnknownPlanException => (HttpStatusCode.BadRequest, 0),
            BillingRejectedException => (HttpStatusCode.UnprocessableEntity, 0),
            BillingUnavailableException => (HttpStatusCode.ServiceUnavailable, 10),
            BillingException => (HttpStatusCode.BadGateway, 0),
            BadHttpRequestException badRequest => ((HttpStatusCode)badRequest.StatusCode, 0),
            _ => (HttpStatusCode.InternalServerError, 0)
        };

        context.Response.StatusCode = (int)status;
        if (retryAfterSeconds > 0)
        {
            context.Response.Headers.RetryAfter = retryAfterSeconds.ToString(CultureInfo.InvariantCulture);
        }

        await context.Response.WriteAsync(new ErrorDetails()
        {
            StatusCode = context.Response.StatusCode,
            Message = exception.Message
        }.ToString());
    }
}
