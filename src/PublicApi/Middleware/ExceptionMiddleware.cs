using System;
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
    private static readonly JsonSerializerOptions PaymentErrorJson = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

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

        if (exception is PaymentException paymentException)
        {
            await WritePaymentErrorAsync(context, paymentException);
        }
        else if (exception is DuplicateException duplicationException)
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
            // Malformed JSON / missing body. The framework message names the parameter, never echoes the body.
            context.Response.StatusCode = badRequest.StatusCode;
            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = context.Response.StatusCode,
                Message = "The request body is missing or is not valid JSON for this endpoint."
            }.ToString());
        }
        else if (exception is UnauthorizedAccessException)
        {
            context.Response.StatusCode = (int)HttpStatusCode.Unauthorized;
            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = context.Response.StatusCode,
                Message = "Authentication is required."
            }.ToString());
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

    private async Task WritePaymentErrorAsync(HttpContext context, PaymentException exception)
    {
        var status = exception.Kind switch
        {
            PaymentErrorKind.NotFound => StatusCodes.Status404NotFound,
            PaymentErrorKind.Conflict => StatusCodes.Status409Conflict,
            PaymentErrorKind.Validation => StatusCodes.Status400BadRequest,
            PaymentErrorKind.Declined => StatusCodes.Status402PaymentRequired,
            PaymentErrorKind.ProviderRejected => StatusCodes.Status422UnprocessableEntity,
            PaymentErrorKind.PayerActionRequired => StatusCodes.Status422UnprocessableEntity,
            PaymentErrorKind.AuthorizationNotRenewable => StatusCodes.Status409Conflict,
            PaymentErrorKind.OutcomeUnknown => StatusCodes.Status503ServiceUnavailable,
            PaymentErrorKind.ProviderUnavailable => StatusCodes.Status502BadGateway,
            _ => StatusCodes.Status500InternalServerError,
        };

        if (status >= 500)
        {
            _logger.LogWarning("Payment request {Method} {Path} failed: {Kind} ({ProviderStatus}, debug_id {DebugId}).",
                context.Request.Method, context.Request.Path, exception.Kind, exception.ProviderStatusCode, exception.ProviderDebugId ?? "n/a");
        }

        if (exception.Kind == PaymentErrorKind.OutcomeUnknown)
        {
            // Repeating the same request resumes the action with the same PayPal-Request-Id and settles it.
            context.Response.Headers.RetryAfter = "5";
        }

        context.Response.StatusCode = status;
        var message = exception.Kind == PaymentErrorKind.OutcomeUnknown
            ? $"{exception.Message} The outcome is not confirmed yet; repeat the same request to settle it (it will not be charged twice)."
            : exception.Message;

        await context.Response.WriteAsync(JsonSerializer.Serialize(new
        {
            StatusCode = status,
            Message = message,
            Error = exception.Kind.ToString(),
            ProviderStatusCode = exception.ProviderStatusCode,
            ProviderErrorName = exception.ProviderErrorName,
            ProviderIssue = exception.ProviderIssue,
            ProviderDebugId = exception.ProviderDebugId,
        }, PaymentErrorJson));
    }
}
