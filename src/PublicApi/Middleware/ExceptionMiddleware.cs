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
        catch (OperationCanceledException) when (httpContext.RequestAborted.IsCancellationRequested)
        {
            // The client went away; there is nobody to answer.
        }
        catch (Exception ex)
        {
            await HandleExceptionAsync(httpContext, ex);
        }
    }

    private async Task HandleExceptionAsync(HttpContext context, Exception exception)
    {
        if (context.Response.HasStarted)
        {
            _logger.LogError(exception, "Unhandled exception after the response started for {Method} {Path}.",
                context.Request.Method, context.Request.Path);
            return;
        }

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
            await HandleBillingExceptionAsync(context, billingException);
        }
        else if (exception is BadHttpRequestException badRequestException)
        {
            // Malformed or missing request body, wrong content type, ...
            context.Response.StatusCode = badRequestException.StatusCode;
            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = context.Response.StatusCode,
                Message = "The request could not be read. Send a valid JSON body with Content-Type: application/json."
            }.ToString());
        }
        else
        {
            _logger.LogError(exception, "Unhandled exception for {Method} {Path}.", context.Request.Method, context.Request.Path);

            context.Response.StatusCode = (int)HttpStatusCode.InternalServerError;
            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = context.Response.StatusCode,
                Message = exception.Message
            }.ToString());
        }
    }

    /// <summary>
    /// Maps billing failures to HTTP status codes. <see cref="BillingException"/> messages are
    /// written for API callers and never contain credentials or raw billing-system payloads.
    /// </summary>
    private async Task HandleBillingExceptionAsync(HttpContext context, BillingException exception)
    {
        var statusCode = exception switch
        {
            SubscriptionPlanNotFoundException => HttpStatusCode.NotFound,
            SubscriptionInProgressException => HttpStatusCode.Conflict,
            DuplicateBillingRequestException => HttpStatusCode.Conflict,
            BillingRejectedException => HttpStatusCode.UnprocessableEntity,
            BillingUnavailableException => HttpStatusCode.ServiceUnavailable,
            BillingNotConfiguredException => HttpStatusCode.ServiceUnavailable,
            _ => HttpStatusCode.BadGateway
        };

        if (exception is BillingUnavailableException { RetryAfter: { } retryAfter })
        {
            var seconds = Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds));
            context.Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
        }

        if ((int)statusCode >= 500)
        {
            _logger.LogError(exception, "Billing failure ({StatusCode}) for {Method} {Path}.",
                (int)statusCode, context.Request.Method, context.Request.Path);
        }
        else
        {
            _logger.LogInformation("Billing request refused ({StatusCode}) for {Method} {Path}: {Reason}",
                (int)statusCode, context.Request.Method, context.Request.Path, exception.Message);
        }

        context.Response.StatusCode = (int)statusCode;
        await context.Response.WriteAsync(new ErrorDetails()
        {
            StatusCode = context.Response.StatusCode,
            Message = exception.Message
        }.ToString());
    }
}
