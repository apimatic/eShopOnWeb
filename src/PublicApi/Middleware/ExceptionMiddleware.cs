using System;
using System.Linq;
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

        if (exception is DuplicateException duplicationException)
        {
            context.Response.StatusCode = (int)HttpStatusCode.Conflict;
            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = context.Response.StatusCode,
                Message = duplicationException.Message
            }.ToString());
        }
        else if (exception is BillingException billingException)
        {
            context.Response.StatusCode = (int)StatusCodeFor(billingException.Failure);
            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = context.Response.StatusCode,
                Message = string.Join(" ", billingException.Details.Prepend(billingException.Message))
            }.ToString());
        }
        else if (exception is BadHttpRequestException badRequestException)
        {
            // Thrown for a missing or malformed request body when running in Development.
            context.Response.StatusCode = badRequestException.StatusCode;
            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = context.Response.StatusCode,
                Message = "The request is missing or malformed."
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

    private static HttpStatusCode StatusCodeFor(BillingFailure failure) => failure switch
    {
        BillingFailure.InvalidRequest => HttpStatusCode.BadRequest,
        BillingFailure.PlanNotFound => HttpStatusCode.NotFound,
        BillingFailure.AlreadyInProgress => HttpStatusCode.Conflict,
        BillingFailure.Rejected => HttpStatusCode.UnprocessableEntity,
        BillingFailure.RateLimited => HttpStatusCode.ServiceUnavailable,
        BillingFailure.OutcomeUnknown => HttpStatusCode.ServiceUnavailable,
        BillingFailure.Timeout => HttpStatusCode.GatewayTimeout,
        _ => HttpStatusCode.BadGateway
    };
}
