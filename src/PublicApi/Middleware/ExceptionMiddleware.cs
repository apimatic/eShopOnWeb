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
        catch (Exception ex)
        {
            await HandleExceptionAsync(httpContext, ex);        
        }
    }

    private async Task HandleExceptionAsync(HttpContext context, Exception exception)
    {
        context.Response.ContentType = "application/json";

        if (exception is BillingException billing)
        {
            var (status, message) = billing.Error switch
            {
                BillingError.InvalidPlan => (400, "Choose an available subscription plan."),
                BillingError.SignupPending => (409, "Signup is awaiting confirmation. Check your subscriptions before retrying."),
                BillingError.Rejected => (422, "The billing provider rejected the signup."),
                BillingError.Unavailable => (503, "Subscription billing is unavailable."),
                BillingError.Timeout => (504, "The billing provider timed out. Check your subscriptions before retrying."),
                _ => (502, "Unexpected response from the billing provider.")
            };
            context.Response.StatusCode = status;
            await context.Response.WriteAsync(new ErrorDetails { StatusCode = status, Message = message }.ToString());
        }
        else if (exception is DuplicateException duplicationException)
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
