using System;
using System.Net;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.PublicApi.Studio;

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

        if (exception is StudioException studio)
        {
            context.Response.StatusCode = (int)studio.Status;
            await context.Response.WriteAsync(System.Text.Json.JsonSerializer.Serialize(new
            {
                statusCode = context.Response.StatusCode,
                message = studio.Reason,
                reason = studio.Reason,
            }));
        }
        else if (exception is OperationCanceledException && !context.RequestAborted.IsCancellationRequested)
        {
            // The request's own time budget ran out.
            context.Response.StatusCode = (int)HttpStatusCode.FailedDependency;
            await context.Response.WriteAsync(System.Text.Json.JsonSerializer.Serialize(new
            {
                statusCode = context.Response.StatusCode,
                message = "The request took too long; please retry.",
                reason = "The request took too long; please retry.",
            }));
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
}
