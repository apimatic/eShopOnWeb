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
            DuplicateException => HttpStatusCode.Conflict,
            PaymentValidationException => HttpStatusCode.BadRequest,
            PaymentNotFoundException => HttpStatusCode.NotFound,
            PaymentConflictException => HttpStatusCode.Conflict,
            PaymentOperatorActionRequiredException => HttpStatusCode.Conflict,
            PayPalApiException payPalException => MapPayPalStatus(payPalException.StatusCode),
            _ => HttpStatusCode.InternalServerError
        };

        context.Response.StatusCode = (int)statusCode;
        var message = exception is PayPalApiException payPalError
            ? payPalError.CombinedDescription()
            : exception.Message;

        await context.Response.WriteAsync(new ErrorDetails()
        {
            StatusCode = context.Response.StatusCode,
            Message = message
        }.ToString());
    }

    private static HttpStatusCode MapPayPalStatus(int payPalStatusCode)
    {
        return payPalStatusCode switch
        {
            400 or 422 => HttpStatusCode.UnprocessableEntity,
            404 => HttpStatusCode.NotFound,
            _ => HttpStatusCode.BadGateway
        };
    }
}
