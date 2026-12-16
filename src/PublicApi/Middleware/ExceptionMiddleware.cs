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

        var statusCode = exception switch
        {
            PaymentNotFoundException => (int)HttpStatusCode.NotFound,
            PaymentValidationException => (int)HttpStatusCode.BadRequest,
            PaymentConflictException => (int)HttpStatusCode.Conflict,
            PaymentActionRequiredException => (int)HttpStatusCode.UnprocessableEntity,
            PaymentProviderException providerException => NormalizeStatusCode(providerException.StatusCode),
            PayPalApiException payPalException => payPalException.StatusCode is 400 or 422
                ? (int)HttpStatusCode.UnprocessableEntity
                : (int)HttpStatusCode.BadGateway,
            DuplicateException => (int)HttpStatusCode.Conflict,
            _ => (int)HttpStatusCode.InternalServerError
        };

        context.Response.StatusCode = statusCode;
        await context.Response.WriteAsync(new ErrorDetails()
        {
            StatusCode = statusCode,
            Message = exception.Message
        }.ToString());
    }

    private static int NormalizeStatusCode(int statusCode)
    {
        return statusCode is >= 400 and <= 599 ? statusCode : (int)HttpStatusCode.BadGateway;
    }
}
