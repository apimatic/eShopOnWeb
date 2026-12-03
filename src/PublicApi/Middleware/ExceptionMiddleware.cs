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

        if (exception is Microsoft.eShopWeb.PublicApi.StudioEndpoints.StudioException studio)
        {
            // the studio features answer a 4xx/5xx with a machine-readable reason and the trace id as correlation id
            context.Response.StatusCode = studio.Status;
            await context.Response.WriteAsync(System.Text.Json.JsonSerializer.Serialize(
                new Microsoft.eShopWeb.PublicApi.StudioEndpoints.StudioErrorDto(studio.Reason, studio.Message, context.TraceIdentifier),
                new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)));
        }
        else if (exception is Microsoft.eShopWeb.PublicApi.StudioEndpoints.UnknownOutcomeException)
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            await context.Response.WriteAsync(System.Text.Json.JsonSerializer.Serialize(
                new Microsoft.eShopWeb.PublicApi.StudioEndpoints.StudioErrorDto("studio-unavailable",
                    "The studio did not confirm the request.", context.TraceIdentifier),
                new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)));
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
