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
        var (statusCode, message) = exception switch
        {
            DuplicateException => (HttpStatusCode.Conflict, exception.Message),
            BadHttpRequestException badRequest => ((HttpStatusCode)badRequest.StatusCode, exception.Message),
            SubscriberNotFoundException => (HttpStatusCode.Unauthorized, exception.Message),
            SubscriptionPlanNotFoundException => (HttpStatusCode.NotFound, exception.Message),
            BillingRejectedException => (HttpStatusCode.UnprocessableEntity, exception.Message),
            BillingUnavailableException or OptionsValidationException => (HttpStatusCode.ServiceUnavailable,
                "Subscription billing is currently unavailable. It is safe to try again later."),
            _ => (HttpStatusCode.InternalServerError, exception.Message)
        };

        // The response doesn't say what went wrong in this case, so the log has to.
        if (statusCode == HttpStatusCode.ServiceUnavailable)
        {
            _logger.LogError(exception, "Subscription billing failed for {Method} {Path}", context.Request.Method, context.Request.Path);
        }

        context.Response.ContentType = "application/json";
        context.Response.StatusCode = (int)statusCode;
        await context.Response.WriteAsync(new ErrorDetails()
        {
            StatusCode = context.Response.StatusCode,
            Message = message
        }.ToString());
    }
}
