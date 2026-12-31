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
    private const string BILLING_UNAVAILABLE_MESSAGE = "Subscription billing is currently unavailable. Please try again later.";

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
        if (exception is BillingException)
        {
            // The caller gets no details about billing outages, so they have to be in the log.
            var level = exception is BillingRejectedException ? LogLevel.Warning : LogLevel.Error;
            _logger.Log(level, exception, "Billing failed for {Method} {Path}", context.Request.Method, context.Request.Path);
        }

        var (statusCode, message) = exception switch
        {
            DuplicateException => (HttpStatusCode.Conflict, exception.Message),
            SubscriptionPlanNotFoundException => (HttpStatusCode.NotFound, exception.Message),
            BillingRejectedException => (HttpStatusCode.UnprocessableEntity, exception.Message),
            BillingException => (HttpStatusCode.ServiceUnavailable, BILLING_UNAVAILABLE_MESSAGE),
            BadHttpRequestException badRequest => ((HttpStatusCode)badRequest.StatusCode, exception.Message),
            _ => (HttpStatusCode.InternalServerError, exception.Message)
        };

        context.Response.ContentType = "application/json";
        context.Response.StatusCode = (int)statusCode;
        await context.Response.WriteAsync(new ErrorDetails()
        {
            StatusCode = context.Response.StatusCode,
            Message = message
        }.ToString());
    }
}
