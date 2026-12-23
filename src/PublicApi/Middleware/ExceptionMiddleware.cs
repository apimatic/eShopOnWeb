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
        if (context.Response.HasStarted)
        {
            _logger.LogError(exception, "Unhandled exception after the response started for {Method} {Path}.", context.Request.Method, context.Request.Path);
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
            context.Response.StatusCode = (int)ToStatusCode(billingException.Kind);
            if (billingException.RetryAfter is { } retryAfter)
            {
                context.Response.Headers.RetryAfter =
                    Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
            }

            // Caller mistakes are expected traffic; only provider/configuration failures deserve a stack trace.
            var callerError = context.Response.StatusCode < StatusCodes.Status500InternalServerError;
            _logger.Log(callerError ? LogLevel.Information : LogLevel.Error, callerError ? null : exception,
                "Subscription billing error ({Kind}) for {Method} {Path}: {Message}",
                billingException.Kind, context.Request.Method, context.Request.Path, billingException.Message);

            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = context.Response.StatusCode,
                Message = billingException.Message
            }.ToString());
        }
        else if (exception is BadHttpRequestException badRequestException)
        {
            // e.g. a request body that is not valid JSON
            context.Response.StatusCode = badRequestException.StatusCode;
            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = context.Response.StatusCode,
                Message = badRequestException.Message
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

    private static HttpStatusCode ToStatusCode(BillingErrorKind kind) => kind switch
    {
        BillingErrorKind.InvalidRequest => HttpStatusCode.BadRequest,
        BillingErrorKind.PlanNotFound => HttpStatusCode.NotFound,
        BillingErrorKind.Rejected => HttpStatusCode.UnprocessableEntity,
        BillingErrorKind.DuplicateSubmission => HttpStatusCode.Conflict,
        BillingErrorKind.Conflict => HttpStatusCode.Conflict,
        BillingErrorKind.Timeout => HttpStatusCode.GatewayTimeout,
        BillingErrorKind.Unavailable => HttpStatusCode.BadGateway,
        // NotConfigured, RateLimited: the capability exists but cannot be served right now.
        _ => HttpStatusCode.ServiceUnavailable
    };
}
