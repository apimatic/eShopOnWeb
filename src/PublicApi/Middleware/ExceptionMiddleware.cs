using System;
using System.Net;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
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
        else if (exception is BillingException billingException)
        {
            await HandleBillingExceptionAsync(context, billingException);
        }
        else if (exception is BadHttpRequestException badRequest)
        {
            // Raised for unreadable request bodies, among other things; that's the caller's error.
            await WriteErrorAsync(context, badRequest.StatusCode, badRequest.Message);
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

    private Task HandleBillingExceptionAsync(HttpContext context, BillingException exception)
    {
        var (status, message) = exception switch
        {
            UnknownSubscriberException => (HttpStatusCode.Unauthorized, exception.Message),
            PlanNotFoundException => (HttpStatusCode.NotFound, exception.Message),
            SubscriptionConflictException => (HttpStatusCode.Conflict, exception.Message),
            PaymentMethodRequiredException or BillingRejectedException =>
                (HttpStatusCode.UnprocessableEntity, exception.Message),
            // The details of these two are for operators, not shoppers.
            BillingConfigurationException =>
                (HttpStatusCode.ServiceUnavailable, "Subscription billing is not available."),
            _ => (HttpStatusCode.ServiceUnavailable,
                "The billing system is temporarily unavailable. Please try again shortly.")
        };

        if (status == HttpStatusCode.ServiceUnavailable)
        {
            _logger.LogError(exception, "Subscription billing request failed: {Reason}", exception.Message);
        }
        else
        {
            _logger.LogInformation("Subscription billing request refused: {Reason}", exception.Message);
        }

        return WriteErrorAsync(context, (int)status, message);
    }

    private static Task WriteErrorAsync(HttpContext context, int statusCode, string message)
    {
        context.Response.StatusCode = statusCode;
        return context.Response.WriteAsync(new ErrorDetails()
        {
            StatusCode = statusCode,
            Message = message
        }.ToString());
    }
}
