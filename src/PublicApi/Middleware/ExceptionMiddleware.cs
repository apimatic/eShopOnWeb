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

        int statusCode;
        string message;

        switch (exception)
        {
            case DuplicateException duplicationException:
                statusCode = (int)HttpStatusCode.Conflict;
                message = duplicationException.Message;
                break;
            case PaymentValidationException validationException:
                statusCode = (int)HttpStatusCode.BadRequest;
                message = validationException.Message;
                break;
            case PaymentNotFoundException notFoundException:
                statusCode = (int)HttpStatusCode.NotFound;
                message = notFoundException.Message;
                break;
            case PaymentConflictException conflictException:
                statusCode = (int)HttpStatusCode.Conflict;
                message = conflictException.Message;
                break;
            case PaymentChallengeRequiredException challengeException:
                statusCode = (int)HttpStatusCode.UnprocessableEntity;
                message = challengeException.Message;
                break;
            case PaymentProviderException providerException:
                statusCode = providerException.StatusCode is >= 400 and <= 599
                    ? providerException.StatusCode
                    : (int)HttpStatusCode.UnprocessableEntity;
                message = providerException.Message;
                break;
            case PaymentConfigurationException configurationException:
                statusCode = (int)HttpStatusCode.InternalServerError;
                message = configurationException.Message;
                break;
            default:
                statusCode = (int)HttpStatusCode.InternalServerError;
                message = exception.Message;
                break;
        }

        context.Response.StatusCode = statusCode;
        await context.Response.WriteAsync(new ErrorDetails
        {
            StatusCode = statusCode,
            Message = message
        }.ToString());
    }
}
