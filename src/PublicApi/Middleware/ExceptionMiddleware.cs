using System;
using System.Globalization;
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
        else if (exception is BadHttpRequestException badRequest)
        {
            // Unreadable input (in Development the framework throws rather than answering 400).
            await WriteErrorAsync(context, (HttpStatusCode)badRequest.StatusCode, badRequest.Message);
        }
        else if (exception is PlanNotFoundException)
        {
            await WriteErrorAsync(context, HttpStatusCode.NotFound, exception.Message);
        }
        else if (exception is PaymentMethodRequiredException)
        {
            await WriteErrorAsync(context, HttpStatusCode.UnprocessableEntity, exception.Message);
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

    private async Task HandleBillingExceptionAsync(HttpContext context, BillingException exception)
    {
        _logger.LogError(exception, "Billing request failed: {Failure}.", exception.Failure);

        switch (exception.Failure)
        {
            case BillingFailure.Rejected:
                var message = exception.Errors.Count > 0 ? string.Join(" ", exception.Errors) : exception.Message;
                await WriteErrorAsync(context, HttpStatusCode.UnprocessableEntity, message);
                break;
            case BillingFailure.RateLimited:
                var seconds = Math.Ceiling((exception.RetryAfter ?? TimeSpan.FromSeconds(30)).TotalSeconds);
                context.Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
                await WriteErrorAsync(context, HttpStatusCode.ServiceUnavailable, "Billing is busy. Please retry shortly.");
                break;
            case BillingFailure.Misconfigured:
                // The details name our settings, so they stay in the log.
                await WriteErrorAsync(context, HttpStatusCode.ServiceUnavailable, "Subscription billing is not available.");
                break;
            default:
                await WriteErrorAsync(context, HttpStatusCode.BadGateway, "The billing system is unavailable. Please try again.");
                break;
        }
    }

    private static Task WriteErrorAsync(HttpContext context, HttpStatusCode statusCode, string message)
    {
        context.Response.StatusCode = (int)statusCode;
        return context.Response.WriteAsync(new ErrorDetails()
        {
            StatusCode = context.Response.StatusCode,
            Message = message
        }.ToString());
    }
}
