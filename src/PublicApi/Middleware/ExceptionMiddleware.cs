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
        catch (Exception ex) when (!httpContext.Response.HasStarted)
        {
            await HandleExceptionAsync(httpContext, ex);
        }
    }

    private async Task HandleExceptionAsync(HttpContext context, Exception exception)
    {
        var (status, message) = Map(exception);
        if (status >= 500)
        {
            _logger.LogError(exception, "Request {Method} {Path} failed with {Status}", context.Request.Method, context.Request.Path, status);
        }
        else
        {
            _logger.LogInformation("Request {Method} {Path} answered {Status}: {Message}", context.Request.Method, context.Request.Path, status, message);
        }

        context.Response.ContentType = "application/json";
        context.Response.StatusCode = status;
        if (status == StatusCodes.Status503ServiceUnavailable)
        {
            context.Response.Headers.RetryAfter = "5";
        }
        await context.Response.WriteAsync(new ErrorDetails
        {
            StatusCode = status,
            Message = message
        }.ToString());
    }

    /// <summary>
    /// One mapping from failure kind to HTTP status for every endpoint. Payment messages are written to be safe to
    /// return (no card data, no SDK type names).
    /// </summary>
    private static (int Status, string Message) Map(Exception exception) => exception switch
    {
        DuplicateException e => ((int)HttpStatusCode.Conflict, e.Message),
        ResourceNotFoundException e => (StatusCodes.Status404NotFound, e.Message),
        PaymentValidationException e => (StatusCodes.Status400BadRequest, e.Message),
        PaymentConflictException e => (StatusCodes.Status409Conflict, e.Message),
        AuthorizationNotRenewableException e => (StatusCodes.Status409Conflict, e.Message),
        PaymentDeclinedException e => (StatusCodes.Status402PaymentRequired, e.Message),
        PaymentActionRequiredException e => (StatusCodes.Status422UnprocessableEntity, e.Message),
        UnauthorizedAccessException e => (StatusCodes.Status401Unauthorized, e.Message),
        Microsoft.AspNetCore.Http.BadHttpRequestException e => (e.StatusCode, "The request body is not valid JSON for this endpoint."),

        // The provider refused the caller's request: the caller can act on it.
        PaymentProviderException { Failure: PaymentProviderFailure.Rejected } e => (StatusCodes.Status422UnprocessableEntity, e.Message),
        // The write may have landed: say so, and that repeating the request settles it without applying it twice.
        PaymentProviderException { Failure: PaymentProviderFailure.OutcomeUnknown } e => (StatusCodes.Status503ServiceUnavailable, e.Message),
        // Our credentials, our quota or a provider outage: not the caller's fault.
        PaymentProviderException { ProviderStatusCode: 429 } => (StatusCodes.Status503ServiceUnavailable, "PayPal is rate limiting requests; retry shortly."),
        PaymentProviderException e => (StatusCodes.Status502BadGateway, e.Message),

        _ => ((int)HttpStatusCode.InternalServerError, exception.Message)
    };
}
