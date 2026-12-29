using System;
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

        if (exception is DuplicateException duplicationException)
        {
            context.Response.StatusCode = (int)HttpStatusCode.Conflict;
            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = context.Response.StatusCode,
                Message = duplicationException.Message
            }.ToString());
        }
        else if (exception is PaymentException payment)
        {
            // one mapping from payment failure kind to HTTP status, caller-safe messages only
            context.Response.StatusCode = payment.Kind switch
            {
                PaymentErrorKind.BadRequest => StatusCodes.Status400BadRequest,
                PaymentErrorKind.NotFound => StatusCodes.Status404NotFound,
                PaymentErrorKind.Conflict => StatusCodes.Status409Conflict,
                PaymentErrorKind.AuthorizationExpired => StatusCodes.Status409Conflict,
                PaymentErrorKind.PaymentDeclined => StatusCodes.Status402PaymentRequired,
                PaymentErrorKind.PayerActionRequired => StatusCodes.Status422UnprocessableEntity,
                PaymentErrorKind.Unprocessable => StatusCodes.Status422UnprocessableEntity,
                _ => StatusCodes.Status502BadGateway
            };
            if (context.Response.StatusCode >= 500)
                _logger.LogError(payment, "Payment failure {Kind} (PayPal debug_id {DebugId})", payment.Kind, payment.DebugId);
            else
                _logger.LogInformation("Payment request refused {Kind}: {Message}", payment.Kind, payment.Message);
            await context.Response.WriteAsync(JsonSerializer.Serialize(new
            {
                statusCode = context.Response.StatusCode,
                code = payment.Kind.ToString(),
                message = payment.Message,
                debugId = payment.DebugId
            }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        }
        else if (exception is BadHttpRequestException bad)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsync(new ErrorDetails() { StatusCode = 400, Message = "The request body is missing or malformed." }.ToString());
        }
        else
        {
            _logger.LogError(exception, "Unhandled exception");
            context.Response.StatusCode = (int)HttpStatusCode.InternalServerError;
            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = context.Response.StatusCode,
                Message = exception.Message
            }.ToString());
        }
    }
}
