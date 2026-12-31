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

        if (exception is DuplicateException duplicationException)
        {
            context.Response.StatusCode = (int)HttpStatusCode.Conflict;
            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = context.Response.StatusCode,
                Message = duplicationException.Message
            }.ToString());
        }
        else if (exception is BillingException billingException)
        {
            context.Response.StatusCode = (int)StatusFor(billingException.Failure);
            if (billingException.Failure is BillingFailure.InProgress or BillingFailure.Unavailable)
            {
                context.Response.Headers.RetryAfter = "5";
            }

            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = context.Response.StatusCode,
                Message = billingException.Errors.Count == 0
                    ? billingException.Message
                    : $"{billingException.Message} {string.Join("; ", billingException.Errors)}"
            }.ToString());
        }
        else if (exception is BadHttpRequestException badRequestException)
        {
            // A body or query string that could not be read is the caller's mistake, not a server fault.
            context.Response.StatusCode = badRequestException.StatusCode;
            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = context.Response.StatusCode,
                Message = "The request could not be read."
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

    private static HttpStatusCode StatusFor(BillingFailure failure) => failure switch
    {
        BillingFailure.InvalidPlan => HttpStatusCode.BadRequest,
        BillingFailure.Rejected => HttpStatusCode.UnprocessableEntity,
        BillingFailure.InProgress => HttpStatusCode.Conflict,
        BillingFailure.Unavailable => HttpStatusCode.ServiceUnavailable,
        _ => HttpStatusCode.BadGateway
    };
}
