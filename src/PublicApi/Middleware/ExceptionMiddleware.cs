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
        else if (TryMapKnownException(exception, out var statusCode, out var message))
        {
            context.Response.StatusCode = statusCode;
            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = statusCode,
                Message = message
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

    private bool TryMapKnownException(Exception exception, out int statusCode, out string message)
    {
        switch (exception)
        {
            case BadHttpRequestException badRequest:
                (statusCode, message) = (badRequest.StatusCode, "The request is malformed");
                return true;
            case SubscriberNotFoundException:
                (statusCode, message) = (StatusCodes.Status401Unauthorized, exception.Message);
                return true;
            case SubscriptionPlanNotFoundException:
                (statusCode, message) = (StatusCodes.Status404NotFound, exception.Message);
                return true;
            case PaymentMethodRequiredException:
                (statusCode, message) = (StatusCodes.Status422UnprocessableEntity, exception.Message);
                return true;
            // The details of billing failures concern the operator, not the shopper: log them, answer generically.
            case BillingRejectedException:
                _logger.LogError(exception, "Billing request rejected");
                (statusCode, message) = (StatusCodes.Status422UnprocessableEntity, "The subscription could not be processed");
                return true;
            case BillingUnavailableException:
                _logger.LogError(exception, "Billing unavailable");
                (statusCode, message) = (StatusCodes.Status503ServiceUnavailable, "Billing is temporarily unavailable, please try again later");
                return true;
            default:
                (statusCode, message) = (0, string.Empty);
                return false;
        }
    }
}
