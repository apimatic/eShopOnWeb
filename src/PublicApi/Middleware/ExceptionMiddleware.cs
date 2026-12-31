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

        if (KnownStatusCode(exception) is HttpStatusCode knownStatus)
        {
            context.Response.StatusCode = (int)knownStatus;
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

    private static HttpStatusCode? KnownStatusCode(Exception exception) => exception switch
    {
        // Minimal APIs throw this for unreadable requests when running in Development.
        BadHttpRequestException badRequest => (HttpStatusCode)badRequest.StatusCode,
        PlanNotFoundException => HttpStatusCode.NotFound,
        BillingRejectedException => HttpStatusCode.UnprocessableEntity,
        BillingUnavailableException => HttpStatusCode.BadGateway,
        BillingNotConfiguredException => HttpStatusCode.ServiceUnavailable,
        SubscriberNotFoundException => HttpStatusCode.Unauthorized,
        _ => null
    };
}
