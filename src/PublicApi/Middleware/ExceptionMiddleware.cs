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
        if (exception is OptionsValidationException)
        {
            _logger.LogError(exception, "The request failed because of invalid configuration");
        }

        context.Response.ContentType = "application/json";

        if (exception is BillingUnavailableException)
        {
            context.Response.Headers.RetryAfter = "60";
        }

        context.Response.StatusCode = (int)GetStatusCode(exception);
        await context.Response.WriteAsync(new ErrorDetails()
        {
            StatusCode = context.Response.StatusCode,
            Message = GetMessage(exception)
        }.ToString());
    }

    private static HttpStatusCode GetStatusCode(Exception exception) => exception switch
    {
        DuplicateException => HttpStatusCode.Conflict,
        SubscriptionPlanNotFoundException => HttpStatusCode.NotFound,
        PaymentMethodRequiredException => HttpStatusCode.UnprocessableEntity,
        BillingRejectedException => HttpStatusCode.UnprocessableEntity,
        BillingUnavailableException => HttpStatusCode.ServiceUnavailable,
        OptionsValidationException => HttpStatusCode.ServiceUnavailable,
        BadHttpRequestException badRequest => (HttpStatusCode)badRequest.StatusCode,
        _ => HttpStatusCode.InternalServerError
    };

    // Which settings are missing or invalid is for the operator, not the caller.
    private static string GetMessage(Exception exception) => exception is OptionsValidationException
        ? "This feature is not configured on the server."
        : exception.Message;
}
