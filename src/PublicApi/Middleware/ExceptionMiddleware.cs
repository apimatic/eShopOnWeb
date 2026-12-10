using System;
using System.Net;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.PublicApi.StudioEndpoints;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Middleware;

public class ExceptionMiddleware
{
    private readonly RequestDelegate _next;
    private readonly Microsoft.Extensions.Logging.ILogger<ExceptionMiddleware> _logger;

    public ExceptionMiddleware(RequestDelegate next, Microsoft.Extensions.Logging.ILogger<ExceptionMiddleware> logger)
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
        else if (StudioException.FromSdk(exception) is { } studio)
        {
            // The app cannot carry out a studio request: a 4xx (or the studio's own failure) with the reason.
            // Only failures of the studio system itself are logged as errors; a refusal is the caller's to fix.
            if (studio.StatusCode >= 500)
            {
                _logger.LogError(exception, "Studio request {Method} {Path} failed with {Status}", context.Request.Method, context.Request.Path.Value, studio.StatusCode);
            }
            else
            {
                _logger.LogInformation("Studio request {Method} {Path} refused with {Status}: {Reason}", context.Request.Method, context.Request.Path.Value, studio.StatusCode, studio.Message);
            }
            context.Response.StatusCode = studio.StatusCode;
            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = context.Response.StatusCode,
                Message = studio.Message
            }.ToString());
        }
        else if (exception is OperationCanceledException && !context.RequestAborted.IsCancellationRequested)
        {
            // The time budget for the studio system ran out; a repeat of the request settles what happened.
            context.Response.StatusCode = (int)HttpStatusCode.GatewayTimeout;
            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = context.Response.StatusCode,
                Message = "The studio system did not answer in time. Try again."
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
