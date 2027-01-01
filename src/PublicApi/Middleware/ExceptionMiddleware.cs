using System;
using System.Net;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Maxio;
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
        catch (MaxioApiException exception)
        {
            _logger.LogWarning("Billing request failed. Maxio status: {Status}. {Reason}", exception.StatusCode, exception.Message);
            var (status, title) = exception.StatusCode switch
            {
                HttpStatusCode.UnprocessableEntity => (StatusCodes.Status422UnprocessableEntity, "Maxio declined the billing request."),
                HttpStatusCode.GatewayTimeout => (StatusCodes.Status504GatewayTimeout, "Maxio did not respond in time."),
                HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable =>
                    (StatusCodes.Status503ServiceUnavailable, "Subscription billing is temporarily unavailable."),
                _ => (StatusCodes.Status502BadGateway, "Maxio could not complete the billing request.")
            };
            var retryAfter = exception.RetryAfter ?? (exception.StatusCode == HttpStatusCode.TooManyRequests ? "120" : null);
            if (retryAfter is not null)
            {
                httpContext.Response.Headers.RetryAfter = retryAfter;
            }

            await Results.Problem(statusCode: status, title: title).ExecuteAsync(httpContext);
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
}
