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

        switch (exception)
        {
            case DuplicateException duplicationException:
                await WriteErrorAsync(context, HttpStatusCode.Conflict, duplicationException.Message);
                break;
            case EntityNotFoundException notFoundException:
                await WriteErrorAsync(context, HttpStatusCode.NotFound, notFoundException.Message);
                break;
            case AccessDeniedException accessDeniedException:
                await WriteErrorAsync(context, HttpStatusCode.Forbidden, accessDeniedException.Message);
                break;
            case StateConflictException stateConflictException:
                await WriteErrorAsync(context, HttpStatusCode.Conflict, stateConflictException.Message);
                break;
            case AuthorizationExpiredException authorizationExpiredException:
                await WriteErrorAsync(context, HttpStatusCode.Conflict, authorizationExpiredException.Message);
                break;
            case BusinessRuleException businessRuleException:
                await WriteErrorAsync(context, HttpStatusCode.BadRequest, businessRuleException.Message);
                break;
            case PaymentProcessingException paymentProcessingException:
                await WriteErrorAsync(context, HttpStatusCode.UnprocessableEntity, paymentProcessingException.Message);
                break;
            case PayPalApiException payPalApiException:
                await WriteErrorAsync(context, HttpStatusCode.BadGateway, payPalApiException.Message);
                break;
            default:
                await WriteErrorAsync(context, HttpStatusCode.InternalServerError, exception.Message);
                break;
        }
    }

    private static async Task WriteErrorAsync(HttpContext context, HttpStatusCode statusCode, string message)
    {
        context.Response.StatusCode = (int)statusCode;
        await context.Response.WriteAsync(new ErrorDetails()
        {
            StatusCode = context.Response.StatusCode,
            Message = message
        }.ToString());
    }
}
