using System;
using System.Net;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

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
        else if (TryMapException(exception, out var statusCode, out var message))
        {
            // The client gets a safe summary; the billing system's own wording belongs in the log.
            if (statusCode >= HttpStatusCode.InternalServerError)
            {
                _logger.LogError(exception, "Request failed with status code {StatusCode}", (int)statusCode);
            }
            else
            {
                _logger.LogInformation("Request failed with status code {StatusCode}: {Reason}", (int)statusCode, exception.Message);
            }

            context.Response.StatusCode = (int)statusCode;
            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = context.Response.StatusCode,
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

    private static bool TryMapException(Exception exception, out HttpStatusCode statusCode, out string message)
    {
        (statusCode, message) = exception switch
        {
            BadHttpRequestException badRequest => ((HttpStatusCode)badRequest.StatusCode, "The request is not valid"),
            SubscriberNotFoundException => (HttpStatusCode.Unauthorized, exception.Message),
            SubscriptionPlanNotFoundException => (HttpStatusCode.NotFound, exception.Message),
            PaymentMethodRequiredException => (HttpStatusCode.UnprocessableEntity, exception.Message),
            BillingRequestRejectedException { IsDuplicateReference: true } =>
                (HttpStatusCode.Conflict, "The same subscription request is already being processed; please try again shortly"),
            BillingRequestRejectedException =>
                (HttpStatusCode.UnprocessableEntity, "The billing system did not accept the subscription"),
            BillingProviderException { IsTransient: true } =>
                (HttpStatusCode.ServiceUnavailable, "The billing system is temporarily unavailable; please try again later"),
            BillingProviderException => (HttpStatusCode.BadGateway, "The billing system could not process the request"),
            OptionsValidationException => (HttpStatusCode.ServiceUnavailable, "Subscription billing is not configured"),
            _ => (default, string.Empty)
        };

        return statusCode != default;
    }
}
