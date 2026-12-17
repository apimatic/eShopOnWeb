using System;
using System.Net;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.PublicApi.Services;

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

        var (statusCode, message) = MapException(exception);
        context.Response.StatusCode = statusCode;

        await context.Response.WriteAsync(new ErrorDetails()
        {
            StatusCode = statusCode,
            Message = message
        }.ToString());
    }

    private static (int StatusCode, string Message) MapException(Exception exception)
    {
        return exception switch
        {
            DuplicateException duplicationException => ((int)HttpStatusCode.Conflict, duplicationException.Message),
            MaxioValidationException validationException => ((int)HttpStatusCode.BadRequest, validationException.Message),
            MaxioNotFoundException notFoundException => ((int)HttpStatusCode.NotFound, notFoundException.Message),
            MaxioConflictException conflictException => ((int)HttpStatusCode.Conflict, conflictException.Message),
            MaxioUnauthorizedException unauthorizedException => ((int)HttpStatusCode.Unauthorized, unauthorizedException.Message),
            MaxioUnknownOutcomeException unknownOutcomeException => ((int)HttpStatusCode.ServiceUnavailable, unknownOutcomeException.Message),
            MaxioProviderException providerException => (MapProviderStatus(providerException), providerException.Message),
            _ => ((int)HttpStatusCode.InternalServerError, "An unexpected error occurred.")
        };
    }

    private static int MapProviderStatus(MaxioProviderException exception)
    {
        var statusCode = exception.ProviderStatusCode;
        if (statusCode is null)
        {
            return (int)HttpStatusCode.BadGateway;
        }

        if (statusCode.Value is 401 or 403)
        {
            return (int)HttpStatusCode.BadGateway;
        }

        if (statusCode.Value == 429)
        {
            return (int)HttpStatusCode.ServiceUnavailable;
        }

        if (statusCode.Value >= 400 && statusCode.Value < 500)
        {
            return statusCode.Value;
        }

        return (int)HttpStatusCode.BadGateway;
    }
}
