using System;
using System.Net;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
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
        catch (OperationCanceledException) when (httpContext.RequestAborted.IsCancellationRequested)
        {
            // The caller disconnected.
        }
        catch (BillingException ex)
        {
            var (status, message) = ex.Failure switch
            {
                BillingFailure.UnknownPlan => (400, "Select an available subscription plan."),
                BillingFailure.ClosedSubscription => (409, "This subscription has ended. Contact support to restart it."),
                BillingFailure.Rejected => (422, "The billing provider could not accept this enrollment."),
                BillingFailure.Unavailable => (503, "Billing is temporarily unavailable. Check your subscriptions before retrying."),
                _ => (502, "The billing provider returned an unexpected response.")
            };
            if (status >= 500)
            {
                logger.LogWarning("Billing request {TraceId} failed with {Failure}", httpContext.TraceIdentifier, ex.Failure);
            }

            await Results.Problem(statusCode: status, title: message).ExecuteAsync(httpContext);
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
