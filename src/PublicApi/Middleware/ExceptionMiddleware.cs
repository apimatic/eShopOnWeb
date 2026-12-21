using System;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Middleware;

public class ExceptionMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ILogger<ExceptionMiddleware> _logger;

    public ExceptionMiddleware(RequestDelegate next, ILogger<ExceptionMiddleware> logger)
    {
        _next = next;
        _logger = logger;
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
        if (context.Response.HasStarted)
        {
            _logger.LogError(exception, "Unable to write error response: response has already started.");
            return;
        }

        _logger.LogError(exception, "Unhandled exception while processing {Path}", context.Request.Path);

        var statusCode = (int)HttpStatusCode.InternalServerError;
        var message = exception.Message;

        switch (exception)
        {
            case MaxioApiException maxioException:
                statusCode = maxioException.StatusCode >= 400 && maxioException.StatusCode <= 499
                    ? maxioException.StatusCode
                    : (int)HttpStatusCode.BadGateway;
                message = maxioException.Errors.Any()
                    ? $"{maxioException.Message}: {string.Join("; ", maxioException.Errors)}"
                    : maxioException.Message;
                break;
            case DuplicateException:
                statusCode = (int)HttpStatusCode.Conflict;
                break;
            case SubscriptionBadRequestException:
                statusCode = (int)HttpStatusCode.BadRequest;
                break;
        }

        context.Response.Clear();
        context.Response.ContentType = "application/json";
        context.Response.StatusCode = statusCode;
        await context.Response.WriteAsync(new ErrorDetails()
        {
            StatusCode = statusCode,
            Message = message
        }.ToString());
    }
}
