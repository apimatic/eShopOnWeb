using System;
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
        catch (OperationCanceledException) when (httpContext.RequestAborted.IsCancellationRequested)
        {
            // The client disconnected. There is no response to write.
        }
        catch (BillingException ex)
        {
            var (status, title) = ex.Failure switch
            {
                BillingFailure.UnknownPlan => (404, "The selected subscription plan is unavailable."),
                BillingFailure.Rejected => (422, "The billing provider rejected this enrollment."),
                BillingFailure.Unavailable => (503, "Subscription billing is temporarily unavailable."),
                BillingFailure.Timeout => (504, "The billing provider timed out. Check your subscriptions before retrying."),
                _ => (502, "Unexpected response from the billing provider.")
            };
            if (status >= 500)
            {
                _logger.LogWarning("Billing failure {Failure} on {Path}, request {RequestId}",
                    ex.Failure, httpContext.Request.Path, httpContext.TraceIdentifier);
            }
            await Results.Problem(statusCode: status, title: title).ExecuteAsync(httpContext);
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
