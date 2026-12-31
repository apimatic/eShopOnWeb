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
        else if (exception is SubscriptionPlanNotFoundException)
        {
            await WriteErrorAsync(context, HttpStatusCode.NotFound, exception.Message);
        }
        else if (exception is BillingException billingException)
        {
            await HandleBillingExceptionAsync(context, billingException);
        }
        else if (exception is BadHttpRequestException badRequest)
        {
            await WriteErrorAsync(context, (HttpStatusCode)badRequest.StatusCode, "The request could not be read");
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

    // Only refusals are passed on to the caller; other billing failures are logged here and kept internal.
    private async Task HandleBillingExceptionAsync(HttpContext context, BillingException exception)
    {
        switch (exception.Kind)
        {
            case BillingErrorKind.Rejected:
                await WriteErrorAsync(context, HttpStatusCode.UnprocessableEntity,
                    exception.Errors.Count > 0
                        ? string.Join(" ", exception.Errors)
                        : "The billing system rejected the request");
                break;
            case BillingErrorKind.Unavailable:
                context.Response.Headers.RetryAfter = "5";
                await WriteErrorAsync(context, HttpStatusCode.ServiceUnavailable,
                    "The billing system is temporarily unavailable. Please try again.");
                break;
            case BillingErrorKind.Misconfigured:
                _logger.LogError(exception, "Subscription billing is misconfigured: {Reason}", exception.Message);
                await WriteErrorAsync(context, HttpStatusCode.ServiceUnavailable,
                    "Subscription billing is not available");
                break;
            default:
                _logger.LogError(exception, "Unexpected billing failure");
                await WriteErrorAsync(context, HttpStatusCode.BadGateway,
                    "The billing system returned an unexpected response");
                break;
        }
    }

    private static async Task WriteErrorAsync(HttpContext context, HttpStatusCode statusCode, string message)
    {
        context.Response.StatusCode = (int)statusCode;
        await context.Response.WriteAsync(new ErrorDetails()
        {
            StatusCode = context.Response.StatusCode,
            Message = message
        }.ToString());
    }
}
