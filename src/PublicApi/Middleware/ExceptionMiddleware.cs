using System;
using System.Net;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Payments;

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

        var statusCode = HttpStatusCode.InternalServerError;
        var message = exception.Message;

        if (exception is DuplicateException duplicationException)
        {
            statusCode = HttpStatusCode.Conflict;
            message = duplicationException.Message;
        }
        else if (exception is PaymentNotFoundException)
        {
            statusCode = HttpStatusCode.NotFound;
        }
        else if (exception is PaymentValidationException)
        {
            statusCode = HttpStatusCode.BadRequest;
        }
        else if (exception is PaymentConflictException)
        {
            statusCode = HttpStatusCode.Conflict;
        }
        else if (exception is PaymentChallengeRequiredException)
        {
            statusCode = HttpStatusCode.UnprocessableEntity;
        }
        else if (exception is PayPalApiException payPalException)
        {
            statusCode = payPalException.StatusCode == 401 || payPalException.StatusCode == 403
                ? HttpStatusCode.BadGateway
                : HttpStatusCode.UnprocessableEntity;
            message = string.IsNullOrWhiteSpace(payPalException.DebugId)
                ? payPalException.Message
                : $"{payPalException.Message} (PayPal debug_id: {payPalException.DebugId})";
        }

        context.Response.StatusCode = (int)statusCode;
        await context.Response.WriteAsync(new ErrorDetails()
        {
            StatusCode = context.Response.StatusCode,
            Message = message
        }.ToString());
    }
}
