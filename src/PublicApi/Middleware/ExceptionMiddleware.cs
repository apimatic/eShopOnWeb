using System;
using System.Net;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Identity;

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
            await WriteErrorAsync(context, (int)HttpStatusCode.Conflict, duplicationException.Message);
        }
        else if (exception is UserNotFoundException)
        {
            // The bearer token did not carry a usable identity (or the user is gone) — re-authenticate.
            await WriteErrorAsync(context, (int)HttpStatusCode.Unauthorized,
                "The request could not be associated with a user; please authenticate again.");
        }
        else if (exception is SubscriptionPlanNotOfferedException planNotOfferedException)
        {
            await WriteErrorAsync(context, (int)HttpStatusCode.BadRequest, planNotOfferedException.Message);
        }
        else if (exception is SubscriptionPendingException subscriptionPendingException)
        {
            await WriteErrorAsync(context, (int)HttpStatusCode.ServiceUnavailable, subscriptionPendingException.Message);
        }
        else if (exception is MaxioProviderException maxioProviderException)
        {
            await WriteErrorAsync(context, MapMaxioProviderStatus(maxioProviderException.ProviderStatusCode),
                maxioProviderException.Message);
        }
        else
        {
            await WriteErrorAsync(context, (int)HttpStatusCode.InternalServerError, exception.Message);
        }
    }

    /// <summary>
    /// Maps a translated Maxio failure to a caller-facing status, keeping distinct failures distinct:
    /// our own credential/quota problems (401/403 → 502, 429 → 503) are not the caller's fault; a
    /// provider 4xx the caller can act on surfaces as the same status; transport failures, provider
    /// 5xx and unknowns are 502.
    /// </summary>
    private static int MapMaxioProviderStatus(int? providerStatusCode)
    {
        if (providerStatusCode is 401 or 403)
        {
            return (int)HttpStatusCode.BadGateway;
        }

        if (providerStatusCode == 429)
        {
            return (int)HttpStatusCode.ServiceUnavailable;
        }

        if (providerStatusCode.HasValue && providerStatusCode.Value >= 400 && providerStatusCode.Value < 500)
        {
            return providerStatusCode.Value;
        }

        return (int)HttpStatusCode.BadGateway;
    }

    private static async Task WriteErrorAsync(HttpContext context, int statusCode, string message)
    {
        context.Response.StatusCode = statusCode;
        await context.Response.WriteAsync(new ErrorDetails()
        {
            StatusCode = statusCode,
            Message = message
        }.ToString());
    }
}