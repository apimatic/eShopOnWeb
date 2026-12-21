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
            await WriteErrorAsync(context, HttpStatusCode.Conflict, duplicationException.Message);
        }
        else if (exception is MaxioConfigurationException configurationException)
        {
            await WriteErrorAsync(context, HttpStatusCode.ServiceUnavailable, configurationException.Message);
        }
        else if (exception is MaxioPlanException planException)
        {
            await WriteErrorAsync(context, HttpStatusCode.UnprocessableEntity, planException.Message);
        }
        else if (exception is MaxioApiException apiException)
        {
            await WriteErrorAsync(context, (HttpStatusCode)MapMaxioStatus(apiException.StatusCode), apiException.Message);
        }
        else
        {
            await WriteErrorAsync(context, HttpStatusCode.InternalServerError, exception.Message);
        }
    }

    private static int MapMaxioStatus(int status) => status switch
    {
        // Upstream credential/permission failures are a server-side misconfiguration,
        // not an authentication failure of the caller.
        400 or 404 or 409 or 422 or 429 => status,
        >= 500 => (int)HttpStatusCode.BadGateway,
        _ => (int)HttpStatusCode.BadGateway
    };

    private static async Task WriteErrorAsync(HttpContext context, HttpStatusCode status, string message)
    {
        context.Response.StatusCode = (int)status;
        await context.Response.WriteAsync(new ErrorDetails()
        {
            StatusCode = context.Response.StatusCode,
            Message = message
        }.ToString());
    }
}
