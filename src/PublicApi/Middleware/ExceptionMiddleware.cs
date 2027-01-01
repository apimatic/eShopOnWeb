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
        catch (BillingException ex)
        {
            if (ex.Failure == BillingFailure.RateLimited)
                httpContext.Response.Headers.RetryAfter = "180";

            var (status, title) = ex.Failure switch
            {
                BillingFailure.InvalidPlan => (400, "This subscription plan is unavailable."),
                BillingFailure.Rejected => (422, "Billing rejected enrollment. Check the plan and account details."),
                BillingFailure.Pending => (409, "Enrollment is unconfirmed. Check your subscriptions before retrying."),
                BillingFailure.RateLimited => (503, "Billing is busy. Retry in a few minutes."),
                BillingFailure.Unavailable => (503, "Billing is temporarily unavailable."),
                BillingFailure.Timeout => (504, "Billing timed out. Check your subscriptions before retrying."),
                _ => (502, "Billing returned an unexpected response.")
            };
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
