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
        catch (OperationCanceledException) when (httpContext.RequestAborted.IsCancellationRequested)
        {
            // The caller is gone, there is no one to respond to.
        }
        catch (Exception ex)
        {
            await HandleExceptionAsync(httpContext, ex);
        }
    }

    private async Task HandleExceptionAsync(HttpContext context, Exception exception)
    {
        // Settings are validated on first use; the details are for the log, not for the caller.
        if (exception is OptionsValidationException)
        {
            exception = new BillingConfigurationException(exception);
        }

        var statusCode = GetStatusCode(exception);
        _logger.Log(statusCode >= HttpStatusCode.InternalServerError ? LogLevel.Error : LogLevel.Information, exception,
            "Request {Method} {Path} failed with status {StatusCode}", context.Request.Method, context.Request.Path, (int)statusCode);

        context.Response.ContentType = "application/json";
        context.Response.StatusCode = (int)statusCode;
        await context.Response.WriteAsync(new ErrorDetails()
        {
            StatusCode = context.Response.StatusCode,
            Message = exception.Message
        }.ToString());
    }

    private static HttpStatusCode GetStatusCode(Exception exception) => exception switch
    {
        DuplicateException => HttpStatusCode.Conflict,
        SubscriberNotFoundException => HttpStatusCode.Unauthorized,
        SubscriptionPlanNotFoundException => HttpStatusCode.NotFound,
        BillingRejectedException or PaymentMethodRequiredException => HttpStatusCode.UnprocessableEntity,
        BillingUnavailableException or BillingConfigurationException => HttpStatusCode.ServiceUnavailable,
        // Thrown for malformed request bodies when running in Development.
        BadHttpRequestException badRequest => (HttpStatusCode)badRequest.StatusCode,
        _ => HttpStatusCode.InternalServerError
    };
}
