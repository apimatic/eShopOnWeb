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
        else if (exception is SubscriptionProviderException providerException)
        {
            // One ladder, one boundary: our credentials/quota surface as 5xx, the provider
            // rejecting the caller's request passes through as that 4xx, transport as 502.
            var statusCode = MapProviderStatusCode(providerException.ProviderStatusCode);
            context.Response.StatusCode = statusCode;
            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = statusCode,
                Message = providerException.Message
            }.ToString());
        }
        else if (exception is SubscriptionOutcomeUnknownException outcomeUnknownException)
        {
            // The write may have landed; the caller should retry (the next attempt settles it).
            context.Response.StatusCode = (int)HttpStatusCode.ServiceUnavailable;
            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = context.Response.StatusCode,
                Message = outcomeUnknownException.Message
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

    private static int MapProviderStatusCode(int? providerStatusCode)
    {
        if (providerStatusCode is 401 or 403)
        {
            // Our credentials or quota — the caller did nothing wrong and cannot fix it.
            return (int)HttpStatusCode.BadGateway;
        }

        if (providerStatusCode == 429)
        {
            // Our quota is spent — retryable later.
            return (int)HttpStatusCode.ServiceUnavailable;
        }

        if (providerStatusCode.HasValue && providerStatusCode.Value >= 400 && providerStatusCode.Value < 500)
        {
            // The provider rejected the caller's request — hand back the same status so they can act.
            return providerStatusCode.Value;
        }

        // Provider 5xx, transport failures, unreadable outcomes.
        return (int)HttpStatusCode.BadGateway;
    }
}
