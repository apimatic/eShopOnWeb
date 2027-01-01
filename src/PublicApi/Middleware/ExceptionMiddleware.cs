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
        else if (exception is Microsoft.eShopWeb.PublicApi.Subscriptions.SubscriptionException sx)
        {
            context.Response.StatusCode = sx.Failure switch
            {
                Microsoft.eShopWeb.PublicApi.Subscriptions.SubscriptionFailure.NotFound => (int)HttpStatusCode.NotFound,
                Microsoft.eShopWeb.PublicApi.Subscriptions.SubscriptionFailure.InvalidPlan => (int)HttpStatusCode.BadRequest,
                Microsoft.eShopWeb.PublicApi.Subscriptions.SubscriptionFailure.Refused => (int)HttpStatusCode.UnprocessableEntity,
                _ => (int)HttpStatusCode.BadGateway
            };
            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = context.Response.StatusCode,
                Message = sx.Message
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
