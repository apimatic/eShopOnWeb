using System;
using System.Net;
using System.Threading.Tasks;
using BlazorShared.Models;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.PublicApi.MaxioBilling;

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
        else if (exception is MaxioBillingException billingException)
        {
            context.Response.StatusCode = billingException.StatusCode;
            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = billingException.StatusCode,
                Message = billingException.Message
            }.ToString());
        }
        else if (exception is ResponseDeserializationException deserializationException)
        {
            var statusCode = (int)deserializationException.StatusCode is >= 400 and < 500
                ? (int)deserializationException.StatusCode
                : (int)HttpStatusCode.BadGateway;
            context.Response.StatusCode = statusCode;
            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = statusCode,
                Message = "Maxio returned a response that could not be processed."
            }.ToString());
        }
        else if (exception is ApiException apiException)
        {
            var statusCode = (int)apiException.StatusCode is >= 400 and < 500
                ? (int)apiException.StatusCode
                : (int)HttpStatusCode.BadGateway;
            context.Response.StatusCode = statusCode;
            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = statusCode,
                Message = $"Maxio rejected the request ({(int)apiException.StatusCode})."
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
