using System;
using System.Collections.Generic;
using System.Net;
using System.Text.Json;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Payments;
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
        else if (MapPaymentException(exception) is { } payment)
        {
            if (payment.StatusCode >= 500)
                _logger.LogWarning("Payment request failed with {Status}: {Message}", payment.StatusCode, payment.Message);
            context.Response.StatusCode = payment.StatusCode;
            await context.Response.WriteAsync(JsonSerializer.Serialize(payment, JsonOptions));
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

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>Caller-facing error body for payment failures.</summary>
    public sealed record PaymentError(int StatusCode, string Code, string Message, string? PayPalDebugId = null, IReadOnlyList<string>? Issues = null);

    /// <summary>
    /// One mapping from payment failure kind to HTTP status, shared by every payment endpoint. Provider
    /// failures that are the shop's problem (our credentials, PayPal down, throttling) are 5xx — never passed
    /// through as if the caller were at fault.
    /// </summary>
    public static PaymentError? MapPaymentException(Exception exception) => exception switch
    {
        PaymentValidationException e => new(400, "VALIDATION_FAILED", e.Message),
        PaymentNotFoundException e => new(404, "NOT_FOUND", e.Message),
        PaymentConflictException e => new(409, "CONFLICT", e.Message),
        AuthorizationNotRenewableException e => new(409, "AUTHORIZATION_NOT_RENEWABLE", e.Message, e.DebugId),
        PaymentGatewayException e => e.Kind switch
        {
            PaymentGatewayErrorKind.Rejected => new(422, "PAYPAL_REJECTED", e.Message, e.DebugId, e.Issues),
            PaymentGatewayErrorKind.NotFound => new(422, "PAYPAL_NOT_FOUND", e.Message, e.DebugId, e.Issues),
            PaymentGatewayErrorKind.ProviderAuthentication => new(502, "PAYMENT_PROVIDER_UNAVAILABLE",
                "The payment provider refused the shop's credentials; an operator must check the PayPal configuration.", e.DebugId),
            PaymentGatewayErrorKind.RateLimited => new(503, "PAYMENT_PROVIDER_BUSY", "The payment provider is throttling requests; try again shortly.", e.DebugId),
            PaymentGatewayErrorKind.ProviderUnavailable => new(503, "PAYMENT_PROVIDER_UNAVAILABLE", e.Message, e.DebugId),
            PaymentGatewayErrorKind.OutcomeUnknown => new(503, "PAYMENT_OUTCOME_UNKNOWN", e.Message, e.DebugId),
            _ => new(502, "PAYMENT_PROVIDER_ERROR", "The payment provider returned a response that could not be processed.", e.DebugId),
        },
        BadHttpRequestException e => new(e.StatusCode, "BAD_REQUEST", "The request could not be read: " + e.Message),
        _ => null,
    };
}
