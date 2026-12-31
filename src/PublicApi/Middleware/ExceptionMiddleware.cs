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

        var message = exception.Message;
        switch (exception)
        {
            case DuplicateException:
                context.Response.StatusCode = (int)HttpStatusCode.Conflict;
                break;
            case SubscriptionPlanNotFoundException:
                context.Response.StatusCode = (int)HttpStatusCode.NotFound;
                break;
            case SubscriptionRejectedException:
                context.Response.StatusCode = (int)HttpStatusCode.UnprocessableEntity;
                break;
            case BadHttpRequestException badRequest:
                context.Response.StatusCode = badRequest.StatusCode;
                break;
            case BillingUnavailableException:
                _logger.LogError(exception, "Subscription billing is unavailable.");
                context.Response.StatusCode = (int)HttpStatusCode.ServiceUnavailable;
                message = "Subscription billing is temporarily unavailable. Please try again later.";
                break;
            default:
                context.Response.StatusCode = (int)HttpStatusCode.InternalServerError;
                break;
        }

        await context.Response.WriteAsync(new ErrorDetails()
        {
            StatusCode = context.Response.StatusCode,
            Message = message
        }.ToString());
    }
}
