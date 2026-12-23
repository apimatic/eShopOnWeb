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
        catch (OperationCanceledException) when (httpContext.RequestAborted.IsCancellationRequested)
        {
            // The caller went away: there is nobody to answer, and it is not a server error.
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
            _logger.LogError(exception, "An exception occurred after the response had started.");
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
        else if (exception is UnknownSubscriptionPlanException unknownPlanException)
        {
            await WriteAsync(context, ApiErrors.Create(StatusCodes.Status400BadRequest, ApiErrors.UnknownPlan,
                unknownPlanException.Message + " Choose one of the plans returned by GET api/subscription-plans."));
        }
        else if (exception is BillingProviderException billingException)
        {
            await WriteAsync(context, MapBillingFailure(context, billingException));
        }
        else if (exception is BadHttpRequestException badRequestException)
        {
            // e.g. a request body that is not valid JSON — the caller's mistake, not a server error.
            await WriteAsync(context, ApiErrors.Create(badRequestException.StatusCode, ApiErrors.InvalidRequest,
                "The request could not be read. Check that the body is valid JSON."));
        }
        else
        {
            _logger.LogError(exception, "Unhandled exception.");
            context.Response.StatusCode = (int)HttpStatusCode.InternalServerError;
            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = context.Response.StatusCode,
                Message = exception.Message
            }.ToString());
        }
    }

    /// <summary>
    /// The one place a billing failure becomes an HTTP status. Failures the shopper can act on keep a 4xx;
    /// the store's own credential, configuration or quota problems and provider outages are 5xx — a shopper
    /// is never told they are unauthorized or throttled when it is the store that is. Messages come from
    /// <see cref="BillingProviderException"/>, which is caller-safe by contract.
    /// </summary>
    private static ApiErrorDetails MapBillingFailure(HttpContext context, BillingProviderException exception)
    {
        switch (exception.Kind)
        {
            case BillingFailureKind.Rejected:
                return ApiErrors.Create(StatusCodes.Status422UnprocessableEntity, ApiErrors.BillingRejected,
                    exception.Message, exception.Details);

            case BillingFailureKind.RateLimited:
                context.Response.Headers.RetryAfter = "30";
                return ApiErrors.Create(StatusCodes.Status503ServiceUnavailable, ApiErrors.BillingBusy, exception.Message);

            case BillingFailureKind.Timeout:
                return ApiErrors.Create(StatusCodes.Status504GatewayTimeout, ApiErrors.BillingTimeout, exception.Message);

            default:
                // Misconfigured, Unavailable, UnreadableResponse — and any kind added later: an unknown is
                // never presented as the caller's error.
                return ApiErrors.Create(StatusCodes.Status502BadGateway, ApiErrors.BillingUnavailable, exception.Message);
        }
    }

    private static Task WriteAsync(HttpContext context, ApiErrorDetails details)
    {
        context.Response.StatusCode = details.StatusCode;
        return context.Response.WriteAsync(details.ToString());
    }
}
