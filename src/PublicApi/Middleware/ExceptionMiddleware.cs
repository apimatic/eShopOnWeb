using System;
using System.Collections.Generic;
using System.Net;
using System.Text.Json;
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

        switch (exception)
        {
            case SubscriptionPlanNotFoundException notFoundException:
                await WriteErrorAsync(context, (int)HttpStatusCode.NotFound, notFoundException.Message);
                break;

            case BillingConfigurationException configurationException:
                _logger.LogError(configurationException, "Subscription billing configuration error.");
                await WriteErrorAsync(context, (int)HttpStatusCode.ServiceUnavailable, configurationException.Message);
                break;

            case BillingProviderException providerException:
                await HandleBillingProviderExceptionAsync(context, providerException);
                break;

            case DuplicateException duplicationException:
                await WriteErrorAsync(context, (int)HttpStatusCode.Conflict, duplicationException.Message);
                break;

            case ArgumentException argumentException:
                await WriteErrorAsync(context, (int)HttpStatusCode.BadRequest, argumentException.Message);
                break;

            default:
                _logger.LogError(exception, "Unhandled exception.");
                await WriteErrorAsync(context, (int)HttpStatusCode.InternalServerError, exception.Message);
                break;
        }
    }

    private async Task HandleBillingProviderExceptionAsync(HttpContext context, BillingProviderException exception)
    {
        var statusCode = exception.IsTimeout
            ? (int)HttpStatusCode.GatewayTimeout
            : exception.UpstreamStatusCode == (int)HttpStatusCode.UnprocessableEntity
                ? (int)HttpStatusCode.UnprocessableEntity
                : (int)HttpStatusCode.BadGateway;

        var message = exception.UpstreamStatusCode == (int)HttpStatusCode.UnprocessableEntity
            ? "The billing provider rejected the request."
            : exception.Message;

        _logger.LogWarning(
            exception,
            "Billing provider error. Upstream status: {UpstreamStatusCode}",
            exception.UpstreamStatusCode);

        await WriteErrorAsync(
            context,
            statusCode,
            message,
            exception.UpstreamStatusCode == (int)HttpStatusCode.UnprocessableEntity ? exception.Errors : null);
    }

    private static async Task WriteErrorAsync(
        HttpContext context,
        int statusCode,
        string message,
        IReadOnlyList<string>? errors = null)
    {
        context.Response.StatusCode = statusCode;
        var payload = errors is { Count: > 0 }
            ? JsonSerializer.Serialize(new { statusCode, message, errors })
            : JsonSerializer.Serialize(new { statusCode, message });

        await context.Response.WriteAsync(payload);
    }
}
