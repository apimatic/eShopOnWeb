using System;
using System.Net;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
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
        var statusCode = HttpStatusCode.InternalServerError;
        string message;

        switch (exception)
        {
            case DuplicateException duplicate:
                statusCode = HttpStatusCode.Conflict;
                message = duplicate.Message;
                break;
            case InvalidPlanException invalidPlan:
                statusCode = HttpStatusCode.BadRequest;
                message = invalidPlan.Message;
                break;
            case SubscriptionConflictException conflict:
                statusCode = HttpStatusCode.Conflict;
                message = conflict.Message;
                break;
            case MaxioApiException maxio:
                statusCode = maxio.StatusCode == HttpStatusCode.TooManyRequests ||
                             (int)maxio.StatusCode >= 500
                    ? HttpStatusCode.ServiceUnavailable
                    : HttpStatusCode.BadGateway;
                message = maxio.ToPublicMessage();
                _logger.LogError(exception, "Maxio API call failed for {Path}.", maxio.RequestPath);
                break;
            default:
                message = exception.Message;
                _logger.LogError(exception, "Unhandled exception while processing {Path}.", context.Request.Path);
                break;
        }

        context.Response.ContentType = "application/json";
        context.Response.StatusCode = (int)statusCode;
        await context.Response.WriteAsync(new ErrorDetails
        {
            StatusCode = context.Response.StatusCode,
            Message = message
        }.ToString());
    }
}
