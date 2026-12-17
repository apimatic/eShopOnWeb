using System;
using System.Net;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.Middleware;

public class ExceptionMiddleware
{
    private readonly RequestDelegate _next;

    public ExceptionMiddleware(RequestDelegate next)
    {
        _next = next;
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
        else if (exception is BillingValidationException validationException)
        {
            context.Response.StatusCode = (int)HttpStatusCode.BadRequest;
            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = context.Response.StatusCode,
                Message = validationException.Message
            }.ToString());
        }
        else if (exception is BillingConflictException conflictException)
        {
            context.Response.StatusCode = (int)HttpStatusCode.Conflict;
            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = context.Response.StatusCode,
                Message = conflictException.Message
            }.ToString());
        }
        else if (exception is BillingProviderException providerException)
        {
            var (statusCode, message) = MapBillingProviderException(providerException);
            context.Response.StatusCode = statusCode;
            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = statusCode,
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

    private static (int StatusCode, string Message) MapBillingProviderException(BillingProviderException exception)
    {
        if (exception.IsOutcomeUnknown)
        {
            return ((int)HttpStatusCode.ServiceUnavailable,
                string.IsNullOrWhiteSpace(exception.Message)
                    ? "Subscription billing could not confirm the outcome. Please retry."
                    : exception.Message);
        }

        if (exception.ProviderStatusCode is 401 or 403)
        {
            return ((int)HttpStatusCode.BadGateway, "Subscription billing is temporarily unavailable.");
        }

        if (exception.ProviderStatusCode is 429)
        {
            return ((int)HttpStatusCode.ServiceUnavailable,
                "Subscription billing is temporarily unavailable. Please retry shortly.");
        }

        if (exception.IsCallerFault && exception.ProviderStatusCode is >= 400 and < 500)
        {
            return (exception.ProviderStatusCode.Value,
                string.IsNullOrWhiteSpace(exception.Message)
                    ? "The subscription request was rejected."
                    : exception.Message);
        }

        return ((int)HttpStatusCode.BadGateway,
            string.IsNullOrWhiteSpace(exception.Message)
                ? "Subscription billing is temporarily unavailable."
                : exception.Message);
    }
}
