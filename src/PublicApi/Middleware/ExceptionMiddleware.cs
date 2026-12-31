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
            await WriteErrorAsync(context, badRequestException.StatusCode, badRequestException.Message);
        }
        else if (exception is SubscriptionPlanNotFoundException planNotFoundException)
        {
            await WriteErrorAsync(context, StatusCodes.Status404NotFound, planNotFoundException.Message);
        }
        else if (exception is BillingRejectedException billingRejectedException)
        {
            await WriteErrorAsync(context, StatusCodes.Status422UnprocessableEntity, billingRejectedException.Message);
        }
        else if (exception is BillingUnavailableException)
        {
            _logger.LogError(exception, "The billing system is unavailable.");
            context.Response.Headers.RetryAfter = "30";
            await WriteErrorAsync(context, StatusCodes.Status503ServiceUnavailable, "Subscription billing is temporarily unavailable. It is safe to try again.");
        }
        else if (exception is BillingConfigurationException)
        {
            _logger.LogError(exception, "The billing integration is misconfigured.");
            await WriteErrorAsync(context, StatusCodes.Status500InternalServerError, "Subscription billing is not available.");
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
