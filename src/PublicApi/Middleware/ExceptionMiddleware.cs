using System;
using System.Net;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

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
        else if (exception is BadHttpRequestException badRequest)
        {
            // Thrown for an unreadable request body; it is the caller's error, not a server fault.
            context.Response.StatusCode = badRequest.StatusCode;
            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = context.Response.StatusCode,
                Message = "The request could not be read."
            }.ToString());
        }
        else if (exception is BillingException billingException)
        {
            await HandleBillingExceptionAsync(context, billingException);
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

    private static async Task HandleBillingExceptionAsync(HttpContext context, BillingException exception)
    {
        var status = exception.Failure switch
        {
            BillingFailure.PlanNotFound => HttpStatusCode.NotFound,
            BillingFailure.Rejected => HttpStatusCode.UnprocessableEntity,
            BillingFailure.InProgress => HttpStatusCode.Conflict,
            BillingFailure.OutcomeUnknown => HttpStatusCode.ServiceUnavailable,
            BillingFailure.Unavailable => HttpStatusCode.ServiceUnavailable,
            // Our credentials or settings, not the caller's: never pass the provider's 401 on to them.
            _ => HttpStatusCode.BadGateway
        };

        var message = exception.Details.Count == 0
            ? exception.Message
            : $"{exception.Message} {string.Join("; ", exception.Details)}";

        if (status >= HttpStatusCode.InternalServerError)
        {
            message = $"{message} (trace {context.TraceIdentifier})";
            context.RequestServices.GetRequiredService<ILogger<ExceptionMiddleware>>()
                .LogError(exception, "Billing request failed: {Failure}, trace {TraceId}",
                    exception.Failure, context.TraceIdentifier);
        }

        if (exception.Failure == BillingFailure.InProgress)
        {
            context.Response.Headers.RetryAfter = "5";
        }

        context.Response.StatusCode = (int)status;
        await context.Response.WriteAsync(new ErrorDetails()
        {
            StatusCode = context.Response.StatusCode,
            Message = message
        }.ToString());
    }
}
