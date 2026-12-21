using System;
using System.Collections.Generic;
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

        var statusCode = HttpStatusCode.InternalServerError;
        var message = exception.Message;

        switch (exception)
        {
            case UnauthorizedAccessException:
                statusCode = HttpStatusCode.Unauthorized;
                message = "Authentication is required for this operation.";
                break;

            case DuplicateException duplicationException:
                statusCode = HttpStatusCode.Conflict;
                message = duplicationException.Message;
                break;

            case ArgumentException or KeyNotFoundException or InvalidOperationException:
                statusCode = HttpStatusCode.BadRequest;
                break;

            case MaxioApiException maxioException:
                statusCode = maxioException.StatusCode switch
                {
                    HttpStatusCode.NotFound => HttpStatusCode.NotFound,
                    HttpStatusCode.BadRequest => HttpStatusCode.BadRequest,
                    HttpStatusCode.UnprocessableEntity => HttpStatusCode.BadRequest,
                    HttpStatusCode.Conflict => HttpStatusCode.Conflict,
                    _ => HttpStatusCode.BadGateway
                };
                // Never surface raw upstream error text or credentials to callers.
                message = "The billing provider could not complete the request.";
                break;
        }

        context.Response.StatusCode = (int)statusCode;
        await context.Response.WriteAsync(new ErrorDetails()
        {
            StatusCode = context.Response.StatusCode,
            Message = message
        }.ToString());
    }
}
