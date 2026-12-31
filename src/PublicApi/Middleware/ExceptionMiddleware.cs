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

        var (statusCode, message) = exception switch
        {
            DuplicateException => (HttpStatusCode.Conflict, exception.Message),
            SubscriptionPlanNotFoundException => (HttpStatusCode.NotFound, exception.Message),
            BadHttpRequestException badRequest => ((HttpStatusCode)badRequest.StatusCode, exception.Message),
            BillingRejectedException => (HttpStatusCode.UnprocessableEntity, exception.Message),
            // Details of billing outages and misconfiguration are logged, not shown to shoppers.
            BillingUnavailableException => (HttpStatusCode.ServiceUnavailable,
                "Subscription billing is temporarily unavailable. Please try again shortly."),
            BillingConfigurationException => (HttpStatusCode.ServiceUnavailable,
                "Subscription billing is not available."),
            BillingException => (HttpStatusCode.BadGateway, "The billing system could not complete the request."),
            _ => (HttpStatusCode.InternalServerError, exception.Message)
        };

        if (exception is BillingConfigurationException)
        {
            _logger.LogError(exception, "Subscription billing is misconfigured");
        }

        context.Response.StatusCode = (int)statusCode;
        await context.Response.WriteAsync(new ErrorDetails()
        {
            StatusCode = context.Response.StatusCode,
            Message = message
        }.ToString());
    }
}
