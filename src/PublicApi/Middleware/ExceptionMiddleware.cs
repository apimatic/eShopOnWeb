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
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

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
        catch (Exception ex) when (!httpContext.Response.HasStarted)
        {
            await HandleExceptionAsync(httpContext, ex);
        }
    }

    private async Task HandleExceptionAsync(HttpContext context, Exception exception)
    {
        context.Response.ContentType = "application/json";

        if (exception is PaymentException payment)
        {
            await WritePaymentErrorAsync(context, payment);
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
            // Malformed JSON / missing body. The message names the parameter, never the submitted values.
            context.Response.StatusCode = badRequest.StatusCode;
            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = context.Response.StatusCode,
                Message = badRequest.Message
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

    private async Task WritePaymentErrorAsync(HttpContext context, PaymentException exception)
    {
        var status = exception.Code switch
        {
            PaymentErrorCode.Validation => StatusCodes.Status400BadRequest,
            PaymentErrorCode.NotFound => StatusCodes.Status404NotFound,
            PaymentErrorCode.InvalidState => StatusCodes.Status409Conflict,
            PaymentErrorCode.OperationInProgress => StatusCodes.Status409Conflict,
            PaymentErrorCode.AuthorizationNotRenewable => StatusCodes.Status409Conflict,
            PaymentErrorCode.RefundExceedsCapturedAmount => StatusCodes.Status422UnprocessableEntity,
            PaymentErrorCode.IdempotencyKeyReused => StatusCodes.Status422UnprocessableEntity,
            PaymentErrorCode.ProviderRejected => StatusCodes.Status422UnprocessableEntity,
            PaymentErrorCode.PayerActionRequired => StatusCodes.Status422UnprocessableEntity,
            PaymentErrorCode.Declined => StatusCodes.Status402PaymentRequired,
            PaymentErrorCode.ProviderConfiguration => StatusCodes.Status502BadGateway,
            PaymentErrorCode.ProviderUnavailable => StatusCodes.Status503ServiceUnavailable,
            PaymentErrorCode.OutcomeUnknown => StatusCodes.Status503ServiceUnavailable,
            _ => StatusCodes.Status500InternalServerError,
        };

        if (status >= 500)
            _logger.LogWarning(exception, "Payment request {Method} {Path} failed: {Code} (PayPal debug id {DebugId}).",
                context.Request.Method, context.Request.Path, exception.Code, exception.ProviderDebugId ?? "n/a");
        else
            _logger.LogInformation("Payment request {Method} {Path} refused: {Code} {Message} (PayPal debug id {DebugId}).",
                context.Request.Method, context.Request.Path, exception.Code, exception.Message, exception.ProviderDebugId ?? "n/a");

        if (exception.Code is PaymentErrorCode.OutcomeUnknown or PaymentErrorCode.ProviderUnavailable)
            context.Response.Headers.RetryAfter = "5";

        context.Response.StatusCode = status;
        await context.Response.WriteAsync(JsonSerializer.Serialize(new
        {
            statusCode = status,
            code = exception.Code.ToString(),
            message = exception.Message,
            paypalDebugId = exception.ProviderDebugId,
            paypalIssue = exception.ProviderIssue,
        }, JsonOptions));
    }
}
