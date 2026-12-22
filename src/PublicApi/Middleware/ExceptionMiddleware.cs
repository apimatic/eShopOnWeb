using System;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Maxio;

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
        else if (exception is MaxioPlanNotFoundException planNotFoundException)
        {
            context.Response.StatusCode = (int)HttpStatusCode.BadRequest;
            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = context.Response.StatusCode,
                Message = planNotFoundException.Message
            }.ToString());
        }
        else if (exception is MaxioApiException maxioException)
        {
            var statusCode = MapMaxioStatusCode(maxioException.StatusCode);
            context.Response.StatusCode = statusCode;
            var message = maxioException.Errors.Any()
                ? string.Join(" | ", maxioException.Errors)
                : maxioException.Message;
            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = statusCode,
                Message = message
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

    /// <summary>
    /// Maps a Maxio API failure onto a meaningful client-facing status code.
    /// Authentication/authorization failures against Maxio indicate a server-side
    /// misconfiguration (bad API key), not a bad caller token, so they surface as 502.
    /// </summary>
    private static int MapMaxioStatusCode(int maxioStatusCode) => maxioStatusCode switch
    {
        404 => (int)HttpStatusCode.NotFound,
        409 => (int)HttpStatusCode.Conflict,
        422 => (int)HttpStatusCode.UnprocessableEntity,
        429 => (int)HttpStatusCode.TooManyRequests,
        _ => (int)HttpStatusCode.BadGateway,
    };
}
