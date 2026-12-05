using System;
using System.Net;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.PublicApi.StudioEndpoints;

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
            // The app cannot carry out the request: a 4xx with a reason the caller can act on or show.
            context.Response.StatusCode = studio.StatusCode;
            await context.Response.WriteAsync(System.Text.Json.JsonSerializer.Serialize(new
            {
                statusCode = studio.StatusCode,
                code = studio.Code,
                message = studio.Message,
            }));
        }
        else if (exception is UnknownOutcomeException)
        {
            context.Response.StatusCode = StatusCodes.Status424FailedDependency;
            await context.Response.WriteAsync(System.Text.Json.JsonSerializer.Serialize(new
            {
                statusCode = 424,
                code = "studio_outcome_unknown",
                message = "The studio system did not confirm the request; send it again to settle it.",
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
