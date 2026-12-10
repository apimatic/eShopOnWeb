using System;
using System.Collections.Generic;
using System.Net;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using PayPalServerSdk.Core.Exceptions;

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
            return;
        }

        if (exception is PaymentConflictException conflictException)
        {
            context.Response.StatusCode = (int)HttpStatusCode.Conflict;
            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = context.Response.StatusCode,
                Message = conflictException.Message
            }.ToString());
            return;
        }

        if (exception is PaymentProviderException providerException)
        {
            var status = MapProviderStatus(providerException);
            context.Response.StatusCode = status;
            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = status,
                Message = DescribeProviderFailure(providerException)
            }.ToString());
            return;
        }

        if (exception is SdkException sdkException)
        {
            var status = sdkException switch
            {
                SdkTimeoutException => (int)HttpStatusCode.GatewayTimeout,
                _ => (int)HttpStatusCode.BadGateway
            };

            context.Response.StatusCode = status;
            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = status,
                Message = "The payment provider could not complete the request. Please try again."
            }.ToString());
            return;
        }

        if (exception is KeyNotFoundException)
        {
            context.Response.StatusCode = (int)HttpStatusCode.NotFound;
            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = context.Response.StatusCode,
                Message = exception.Message
            }.ToString());
            return;
        }

        if (exception is UnauthorizedAccessException)
        {
            context.Response.StatusCode = (int)HttpStatusCode.Forbidden;
            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = context.Response.StatusCode,
                Message = "You do not have access to this resource."
            }.ToString());
            return;
        }

        if (exception is ArgumentException or InvalidOperationException)
        {
            context.Response.StatusCode = (int)HttpStatusCode.BadRequest;
            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = context.Response.StatusCode,
                Message = exception.Message
            }.ToString());
            return;
        }

        context.Response.StatusCode = (int)HttpStatusCode.InternalServerError;
        await context.Response.WriteAsync(new ErrorDetails()
        {
            StatusCode = context.Response.StatusCode,
            Message = exception.Message
        }.ToString());
    }

    private static int MapProviderStatus(PaymentProviderException exception)
    {
        if (exception.RequiresShopperAction)
        {
            return (int)HttpStatusCode.Conflict;
        }

        if (exception.StatusCode is >= 400 and < 500 and not 401 and not 403)
        {
            return exception.StatusCode.Value;
        }

        return (int)HttpStatusCode.BadGateway;
    }

    private static string DescribeProviderFailure(PaymentProviderException exception)
    {
        if (exception.RequiresShopperAction)
        {
            return exception.Message;
        }

        var correlation = string.IsNullOrWhiteSpace(exception.DebugId)
            ? string.Empty
            : $" (PayPal debug id: {exception.DebugId})";

        return $"{exception.Message}{correlation}";
    }
}
