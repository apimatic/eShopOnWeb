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
        else if (exception is BadHttpRequestException badRequestException)
        {
            // e.g. a body that is not valid JSON: the caller's mistake, not a server fault
            context.Response.StatusCode = badRequestException.StatusCode;
            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = context.Response.StatusCode,
                Message = badRequestException.Message
            }.ToString());
        }
        else if (exception is BillingException billingException)
        {
            var (statusCode, message) = DescribeBillingFailure(billingException);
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

    private (HttpStatusCode, string) DescribeBillingFailure(BillingException exception)
    {
        switch (exception)
        {
            case SubscriptionPlanNotFoundException:
                return (HttpStatusCode.NotFound, exception.Message);
            case BillingRejectedException:
                return (HttpStatusCode.UnprocessableEntity, exception.Message);
            case BillingConfigurationException:
                // The detail is for operators, not for the caller.
                _logger.LogError(exception, "Subscription billing is misconfigured.");
                return (HttpStatusCode.ServiceUnavailable, "Subscription billing is not available.");
            default:
                _logger.LogError(exception, "The billing system call failed.");
                return (HttpStatusCode.BadGateway, "The billing system is temporarily unavailable. Please try again.");
        }
    }
}
