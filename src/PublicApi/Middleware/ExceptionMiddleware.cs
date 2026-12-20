using System;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.PublicApi.Maxio;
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
            await WriteAsync(context, duplicationException.Message);
        }
        else if (exception is MaxioApiException maxioException)
        {
            // Upstream failures are reported as gateway errors; the raw Maxio body may
            // contain account data and is logged server-side only.
            var statusCode = maxioException.StatusCode switch
            {
                HttpStatusCode.BadRequest => HttpStatusCode.BadRequest,
                HttpStatusCode.UnprocessableEntity => HttpStatusCode.UnprocessableEntity,
                HttpStatusCode.NotFound => HttpStatusCode.NotFound,
                _ => HttpStatusCode.BadGateway
            };

            _logger.LogWarning(exception,
                "Maxio request failed with upstream status {UpstreamStatus} (correlation {CorrelationId}).",
                (int)maxioException.StatusCode, context.TraceIdentifier);

            context.Response.StatusCode = (int)statusCode;
            await WriteAsync(context, "The billing provider could not complete the request.");
        }
        else if (exception is SubscriptionPlanNotFoundException planNotFoundException)
        {
            context.Response.StatusCode = (int)HttpStatusCode.NotFound;
            await WriteAsync(context, planNotFoundException.Message);
        }
        else if (exception is MaxioConfigurationException)
        {
            _logger.LogError(exception, "Maxio billing is misconfigured (correlation {CorrelationId}).", context.TraceIdentifier);
            context.Response.StatusCode = (int)HttpStatusCode.ServiceUnavailable;
            await WriteAsync(context, "Subscription billing is temporarily unavailable.");
        }
        else if (exception is HttpRequestException)
        {
            _logger.LogError(exception, "Could not reach Maxio (correlation {CorrelationId}).", context.TraceIdentifier);
            context.Response.StatusCode = (int)HttpStatusCode.BadGateway;
            await WriteAsync(context, "The billing provider could not be reached.");
        }
        else
        {
            _logger.LogError(exception, "Unhandled API error (correlation {CorrelationId}).", context.TraceIdentifier);
            context.Response.StatusCode = (int)HttpStatusCode.InternalServerError;
            await WriteAsync(context, "An unexpected error occurred.");
        }
    }

    private static Task WriteAsync(HttpContext context, string message)
    {
        return context.Response.WriteAsync(new ErrorDetails()
        {
            StatusCode = context.Response.StatusCode,
            Message = message
        }.ToString());
    }
}
