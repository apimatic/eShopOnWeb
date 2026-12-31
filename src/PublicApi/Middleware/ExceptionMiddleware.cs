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
        else if (exception is PlanNotFoundException planNotFoundException)
        {
            await WriteErrorAsync(context, StatusCodes.Status404NotFound, planNotFoundException.Message);
        }
        else if (exception is PaymentMethodRequiredException paymentMethodRequiredException)
        {
            await WriteErrorAsync(context, StatusCodes.Status422UnprocessableEntity, paymentMethodRequiredException.Message);
        }
        else if (exception is BillingProviderException billingProviderException)
        {
            // The details are for operators; the caller only learns whether trying again makes sense.
            _logger.LogError(billingProviderException, "Billing request failed");
            if (billingProviderException.IsUnavailable)
            {
                await WriteErrorAsync(context, StatusCodes.Status503ServiceUnavailable, "Subscription billing is temporarily unavailable. Please try again later.");
            }
            else
            {
                await WriteErrorAsync(context, StatusCodes.Status502BadGateway, "The subscription billing request could not be completed.");
            }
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
