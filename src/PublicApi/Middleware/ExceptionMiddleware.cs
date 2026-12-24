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
        catch (BadHttpRequestException ex)
        {
            // Minimal API binding failures throw in Development instead of setting the response status.
            await Results.Problem(statusCode: ex.StatusCode, title: "Invalid request.").ExecuteAsync(httpContext);
        }
        catch (BillingException ex)
        {
            var (status, message) = ex.Failure switch
            {
                BillingFailure.UnknownPlan => (400, "Choose an available subscription plan."),
                BillingFailure.Conflict => (409, "Enrollment is not yet confirmed. Check your subscriptions before retrying."),
                BillingFailure.Rejected => (422, "The billing service declined enrollment."),
                BillingFailure.Unavailable => (503, "Billing is temporarily unavailable."),
                BillingFailure.Timeout => (504, "Billing timed out. Check your subscriptions before retrying."),
                _ => (502, "Could not confirm the billing service response.")
            };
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
