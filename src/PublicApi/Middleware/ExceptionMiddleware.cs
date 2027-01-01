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
        catch (BadHttpRequestException ex)
        {
            await Results.Problem("Invalid request.", statusCode: ex.StatusCode).ExecuteAsync(httpContext);
        }
        catch (MaxioException ex)
        {
            var (status, message) = ex.Error switch
            {
                MaxioError.Configuration => (503, "Subscription billing is not configured."),
                MaxioError.PlanUnavailable => (404, "This plan is unavailable."),
                MaxioError.Conflict => (409, "Enrollment is unconfirmed. Check your subscriptions before retrying."),
                MaxioError.Rejected => (422, "The billing provider rejected this request."),
                MaxioError.RateLimited => (503, "Billing is busy. Please try again in a few minutes."),
                MaxioError.Timeout => (504, "Billing timed out. Check your subscriptions before retrying."),
                _ => (502, "Unable to confirm the response from billing.")
            };
            if (status >= 500) logger.LogWarning("Subscription billing failed with {Error}", ex.Error);
            if (ex.Error == MaxioError.RateLimited) httpContext.Response.Headers.RetryAfter = "120";
            await Results.Problem(message, statusCode: status).ExecuteAsync(httpContext);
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
