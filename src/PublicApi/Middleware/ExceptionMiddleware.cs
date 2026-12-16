using System;
using System.Net;
using System.Text.Json;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.PublicApi.Payments;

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

        if (exception is PaymentException paymentException)
        {
            context.Response.StatusCode = paymentException.StatusCode;
            await WriteErrorAsync(context, paymentException.StatusCode, paymentException.Code, paymentException.Message);
            return;
        }

        if (exception is PayPalGatewayException gatewayException)
        {
            var (status, message) = MapPayPalFailure(gatewayException);
            context.Response.StatusCode = status;
            await WriteErrorAsync(context, status, gatewayException.Kind.ToString(), message);
            return;
        }

        if (exception is DuplicateException duplicationException)
        {
            context.Response.StatusCode = (int)HttpStatusCode.Conflict;
            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = context.Response.StatusCode,
                Message = duplicationException.Message
            }.ToString());
            return;
        }

        context.Response.StatusCode = (int)HttpStatusCode.InternalServerError;
        await context.Response.WriteAsync(new ErrorDetails()
        {
            StatusCode = context.Response.StatusCode,
            Message = exception.Message
        }.ToString());
    }

    private static (int Status, string Message) MapPayPalFailure(PayPalGatewayException exception)
    {
        return exception.Kind switch
        {
            PayPalFailureKind.ProviderRejected => MapProviderRejected(exception),
            PayPalFailureKind.Authentication => (502, "PayPal authentication failed; check the configured PayPal credentials."),
            PayPalFailureKind.Timeout => (504, "PayPal did not respond in time."),
            PayPalFailureKind.Connection => (502, "PayPal is unavailable."),
            PayPalFailureKind.Deserialization => (502, "PayPal returned a response that could not be processed."),
            PayPalFailureKind.UnknownOutcome => (502, exception.Message),
            _ => (502, "PayPal request failed.")
        };
    }

    private static (int Status, string Message) MapProviderRejected(PayPalGatewayException exception)
    {
        var providerStatus = exception.StatusCode ?? 502;
        var debug = string.IsNullOrWhiteSpace(exception.ProviderDebugId)
            ? string.Empty
            : $" (PayPal debug_id: {exception.ProviderDebugId})";
        var message = $"{exception.Message}{debug}";

        if (providerStatus is 401 or 403)
        {
            return (502, "PayPal rejected the merchant credentials.");
        }

        if (providerStatus == 429)
        {
            return (503, "PayPal rate limit reached; try again later.");
        }

        if (providerStatus is >= 400 and < 500)
        {
            return (providerStatus, message);
        }

        return (502, message);
    }

    private static async Task WriteErrorAsync(HttpContext context, int statusCode, string code, string message)
    {
        var payload = JsonSerializer.Serialize(new
        {
            statusCode,
            code,
            message
        });
        await context.Response.WriteAsync(payload);
    }
}
