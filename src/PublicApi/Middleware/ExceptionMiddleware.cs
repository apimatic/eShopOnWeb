using System;
using System.Net;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Middleware;

public class ExceptionMiddleware
{
    private readonly RequestDelegate _next;

    public ExceptionMiddleware(RequestDelegate next)
    {
        _next = next;
    }

    public async Task InvokeAsync(HttpContext httpContext, ILogger<ExceptionMiddleware> logger)
    {
        try
        {
            await _next(httpContext);
        }
        catch (MaxioException ex)
        {
            logger.LogWarning("Billing request failed: {Reason}, trace {TraceId}", ex.Error, httpContext.TraceIdentifier);
            var (status, title) = ex.Error switch
            {
                MaxioError.Unconfigured => (503, "Subscription billing is not configured for this environment."),
                MaxioError.RateLimited => (503, "Billing is temporarily busy. Try again in a few minutes."),
                MaxioError.Conflict => (409, "Enrollment is being processed. Check your subscriptions before retrying."),
                MaxioError.Rejected => (422, "The billing provider rejected the request."),
                MaxioError.Timeout => (504, "Billing timed out. Check your subscriptions before retrying."),
                _ => (502, "Unable to confirm the billing result. Check your subscriptions before retrying.")
            };
            await Results.Problem(statusCode: status, title: title).ExecuteAsync(httpContext);
        }
        catch (OperationCanceledException) when (httpContext.RequestAborted.IsCancellationRequested)
        {
            // The caller disconnected. There is no response to write.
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
