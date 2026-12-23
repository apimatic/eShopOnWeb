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
        else if (GetKnownError(exception) is { } knownError)
        {
            context.Response.StatusCode = (int)knownError.StatusCode;
            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = context.Response.StatusCode,
                Message = knownError.Message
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

    private (HttpStatusCode StatusCode, string Message)? GetKnownError(Exception exception)
    {
        switch (exception)
        {
            case BadHttpRequestException badRequest:
                return ((HttpStatusCode)badRequest.StatusCode, badRequest.Message);
            case SubscriptionPlanNotFoundException planNotFound:
                return (HttpStatusCode.NotFound, planNotFound.Message);
            case BillingRejectedException rejected:
                return (HttpStatusCode.UnprocessableEntity, rejected.Message);
            case BillingProviderException provider:
                return (provider.IsTransient ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.BadGateway, provider.Message);
            case OptionsValidationException invalidOptions:
                _logger.LogError(invalidOptions, "The request needs a feature that is not configured correctly");
                return (HttpStatusCode.ServiceUnavailable, "This feature is not configured.");
            default:
                return null;
        }
    }
}
