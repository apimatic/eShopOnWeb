using System;
using System.Net;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.PublicApi.Subscriptions;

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
            await WriteAsync(context, (int)HttpStatusCode.Conflict, duplicationException.Message);
        }
        else if (exception is BillingRequestException billingRequest)
        {
            await WriteAsync(context, (int)HttpStatusCode.BadRequest, billingRequest.Message);
        }
        else if (exception is BillingConflictException billingConflict)
        {
            await WriteAsync(context, (int)HttpStatusCode.Conflict, billingConflict.Message);
        }
        else if (exception is BillingProviderException providerFailure)
        {
            // 401/403 and 429 are our credentials/quota, not the caller's fault; an unmapped
            // status is an unknown, so both go to a 5xx rather than being passed through.
            var status = providerFailure.ProviderStatus switch
            {
                401 or 403 => (int)HttpStatusCode.BadGateway,
                429 => (int)HttpStatusCode.ServiceUnavailable,
                >= 400 and < 500 => providerFailure.ProviderStatus.Value,
                _ => (int)HttpStatusCode.BadGateway
            };
            await WriteAsync(context, status, providerFailure.Message);
        }
        else
        {
            await WriteAsync(context, (int)HttpStatusCode.InternalServerError, exception.Message);
        }
    }

    private static async Task WriteAsync(HttpContext context, int status, string message)
    {
        context.Response.StatusCode = status;
        await context.Response.WriteAsync(new ErrorDetails
        {
            StatusCode = status,
            Message = message
        }.ToString());
    }
}
