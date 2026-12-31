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

        context.Response.StatusCode = (int)GetStatusCode(exception);
        await context.Response.WriteAsync(new ErrorDetails()
        {
            StatusCode = context.Response.StatusCode,
            Message = exception.Message
        }.ToString());
    }

    private static HttpStatusCode GetStatusCode(Exception exception) => exception switch
    {
        DuplicateException or BillingConflictException => HttpStatusCode.Conflict,
        SubscriberNotFoundException => HttpStatusCode.Unauthorized,
        SubscriptionPlanNotFoundException => HttpStatusCode.NotFound,
        BillingRejectedException => HttpStatusCode.UnprocessableEntity,
        BillingUnavailableException => HttpStatusCode.ServiceUnavailable,
        BadHttpRequestException badRequest => (HttpStatusCode)badRequest.StatusCode, // e.g. malformed JSON
        _ => HttpStatusCode.InternalServerError
    };
}
